use std::collections::HashSet;
use std::net::{IpAddr, SocketAddr};
use std::num::{NonZeroU64, NonZeroUsize};
use std::sync::Arc;
use std::time::Duration;

use arc_swap::ArcSwap;
use rama::{
    Layer as _, Service,
    error::BoxError,
    graceful::Scope,
    http::proxy::{h3::Http3MitmRelay, mitm::DefaultErrorResponse},
    layer::{ArcLayer, ConsumeErrLayer},
    net::{
        address::{HostWithPort, SocketAddress},
        stream::Socket as _,
        tls::ApplicationProtocol,
    },
    quic::{
        proto::VarInt,
        proxy::{
            AssociationLimits, InputWithQuicClientHello, PeekQuicClientHelloService,
            QuicAdmissionLayer, QuicAssociationAdmission, QuicMitmIngress, QuicMitmIngressConfig,
            QuicMitmRelay, QuicRelay,
        },
        tls::BoringTlsProvider,
    },
    service::service_fn,
    tls::{
        alpn::AlpnRouter,
        boring::{
            core::{pkey::PKey, x509::X509},
            proxy::cert_issuer::{
                BoringMitmCertIssuerCacheConfig, CachedBoringMitmCertIssuer,
                InMemoryBoringMitmCertIssuer,
            },
        },
        client::TlsClientConfig,
    },
    udp::{
        DatagramDemux, DemuxBytes, DemuxConfig, DemuxedSocket, PrefixedDatagramSocket,
        UdpPacketSender, UdpPacketSocket,
        proxy::{DatagramForwardService, DatagramToProxyBridge, EcnPolicy},
    },
    utils::octets::{kib, mib},
};
use tracing::{error, info, warn};

use crate::config::{EdgeProtocol, MitmConfig, RouteDecision, RouterTable};
use crate::mitm::RulesMiddlewareLayer;
use crate::resolver::EdgeResolver;
use crate::roto_engine::RotoEngine;
use crate::rules::CompiledRulesEngine;

const QUIC_MITM_FAILURE_CODE: u32 = 0x0101;

type QuicAssociation = PrefixedDatagramSocket<DemuxedSocket<UdpPacketSender>>;

/// Holds the `rama` QUIC/HTTP3 MITM relay configured from the same in-memory
/// Intermediate CA, rules engine, and Roto JIT engine as TCP MITM.
/// When started via [`QuicMitmRuntime::start`], it binds a loopback UDP socket
/// that `udp_proxy.rs` relays `RouteDecision::Terminate` QUIC flows into.
pub struct QuicMitmRuntime {
    _scope: Scope,
    pub ingress: QuicMitmIngress,
    pub has_issuer: bool,
    pub local_addr: Option<SocketAddr>,
    pub ca_cert_pem: String,
    pub ca_key_pem: String,
    pub cache_capacity: usize,
    pub leaf_ttl_days: u32,
}

impl QuicMitmRuntime {
    pub fn build(
        cfg: &MitmConfig,
        rules: Arc<ArcSwap<CompiledRulesEngine>>,
        roto: RotoEngine,
    ) -> Result<Option<Self>, String> {
        if !cfg.enabled {
            return Ok(None);
        }

        let (cert_pem, key_pem) = match (
            cfg.ca_cert_pem
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty()),
            cfg.ca_key_pem
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty()),
        ) {
            (Some(c), Some(k)) => (c, k),
            _ => return Ok(None),
        };

        let ca_cert = X509::from_pem(cert_pem.as_bytes())
            .map_err(|e| format!("Failed parsing CA cert PEM for QUIC MITM: {e}"))?;
        let ca_key = PKey::private_key_from_pem(key_pem.as_bytes())
            .map_err(|e| format!("Failed parsing CA key PEM for QUIC MITM: {e}"))?;

        let cache_capacity = cfg.leaf_cache_capacity.clamp(64, 65_536);
        let leaf_ttl_days = cfg.leaf_ttl_days.clamp(1, 30);

        let scope = Scope::new().with_grace(Duration::from_secs(15));
        let weak_scope = scope.clone_weak();

        let issuer = InMemoryBoringMitmCertIssuer::new(ca_cert, ca_key);
        let cache_cfg = BoringMitmCertIssuerCacheConfig {
            max_size: NonZeroU64::new(cache_capacity as u64).unwrap_or(NonZeroU64::MIN),
            ttl: Some(Duration::from_secs(u64::from(leaf_ttl_days) * 86_400)),
        };
        let cached_issuer = CachedBoringMitmCertIssuer::new_with_config(issuer, cache_cfg);

        let h3_relay = Http3MitmRelay::new(weak_scope.clone()).with_http_middleware((
            ConsumeErrLayer::trace_as_debug().with_response(DefaultErrorResponse::new()),
            RulesMiddlewareLayer { rules, roto },
            ArcLayer::new(),
        ));

        let ingress = QuicMitmIngress::new(
            weak_scope.clone(),
            QuicMitmIngressConfig {
                max_registered_connections: rama::utils::macros::nonzero!(256),
                max_paths_per_connection: rama::utils::macros::nonzero!(4),
                path_validation_timeout: Duration::from_secs(5),
                capabilities: None,
            },
        );

        let egress_tls = TlsClientConfig::default_http();
        let _terminate = QuicMitmRelay::new(
            cached_issuer,
            weak_scope,
            egress_tls,
            VarInt::from_u32(QUIC_MITM_FAILURE_CODE),
        )
        .with_migration_ingress(ingress.clone())
        .into_layer(
            AlpnRouter::new(ApplicationProtocol::HTTP_3, h3_relay)
                .with_fallback(QuicRelay::new(VarInt::from_u32(QUIC_MITM_FAILURE_CODE))),
        );

        info!(
            ech_enabled = cfg.ech_enabled,
            "Initialized rama QUIC/HTTP3 MITM relay with shared rules & Roto middleware"
        );

        Ok(Some(Self {
            _scope: scope,
            ingress,
            has_issuer: true,
            local_addr: None,
            ca_cert_pem: cert_pem.to_string(),
            ca_key_pem: key_pem.to_string(),
            cache_capacity,
            leaf_ttl_days,
        }))
    }

    /// Starts a live loopback `rama` QUIC/HTTP3 MITM server bound to `127.0.0.1:0`.
    /// Must be called from inside an active Tokio runtime.
    pub async fn start(
        cfg: &MitmConfig,
        rules: Arc<ArcSwap<CompiledRulesEngine>>,
        roto: RotoEngine,
        router: Arc<ArcSwap<RouterTable>>,
        resolver: Arc<ArcSwap<EdgeResolver>>,
    ) -> Result<Option<Self>, String> {
        if !cfg.enabled {
            return Ok(None);
        }

        let (cert_pem, key_pem) = match (
            cfg.ca_cert_pem
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty()),
            cfg.ca_key_pem
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty()),
        ) {
            (Some(c), Some(k)) => (c, k),
            _ => return Ok(None),
        };

        let ca_cert = X509::from_pem(cert_pem.as_bytes())
            .map_err(|e| format!("Failed parsing CA cert PEM for QUIC MITM: {e}"))?;
        let ca_key = PKey::private_key_from_pem(key_pem.as_bytes())
            .map_err(|e| format!("Failed parsing CA key PEM for QUIC MITM: {e}"))?;

        let cache_capacity = cfg.leaf_cache_capacity.clamp(64, 65_536);
        let leaf_ttl_days = cfg.leaf_ttl_days.clamp(1, 30);

        let scope = Scope::new().with_grace(Duration::from_secs(15));
        let weak_scope = scope.clone_weak();

        let issuer = InMemoryBoringMitmCertIssuer::new(ca_cert, ca_key);
        let cache_cfg = BoringMitmCertIssuerCacheConfig {
            max_size: NonZeroU64::new(cache_capacity as u64).unwrap_or(NonZeroU64::MIN),
            ttl: Some(Duration::from_secs(u64::from(leaf_ttl_days) * 86_400)),
        };
        let cached_issuer = CachedBoringMitmCertIssuer::new_with_config(issuer, cache_cfg);

        let h3_relay = Http3MitmRelay::new(weak_scope.clone()).with_http_middleware((
            ConsumeErrLayer::trace_as_debug().with_response(DefaultErrorResponse::new()),
            RulesMiddlewareLayer { rules, roto },
            ArcLayer::new(),
        ));

        let ingress = QuicMitmIngress::new(
            weak_scope.clone(),
            QuicMitmIngressConfig {
                max_registered_connections: rama::utils::macros::nonzero!(256),
                max_paths_per_connection: rama::utils::macros::nonzero!(4),
                path_validation_timeout: Duration::from_secs(5),
                capabilities: None,
            },
        );

        let egress_tls = TlsClientConfig::default_http();
        let terminate = Arc::new(
            QuicMitmRelay::new(
                cached_issuer,
                weak_scope.clone(),
                egress_tls,
                VarInt::from_u32(QUIC_MITM_FAILURE_CODE),
            )
            .with_migration_ingress(ingress.clone())
            .into_layer(
                AlpnRouter::new(ApplicationProtocol::HTTP_3, h3_relay)
                    .with_fallback(QuicRelay::new(VarInt::from_u32(QUIC_MITM_FAILURE_CODE))),
            ),
        );

        let forward = Arc::new(DatagramForwardService::new(
            NonZeroUsize::new(65_536).expect("nonzero"),
            EcnPolicy::Discard,
        ));

        let supervisor = ingress.clone();
        let route_router = Arc::clone(&router);
        let route_resolver = Arc::clone(&resolver);
        let route_forward = Arc::clone(&forward);
        let route_terminate = Arc::clone(&terminate);

        let route = service_fn(move |input: InputWithQuicClientHello<QuicAssociation>| {
            let supervisor = supervisor.clone();
            let router = Arc::clone(&route_router);
            let resolver = Arc::clone(&route_resolver);
            let terminate = Arc::clone(&route_terminate);
            let forward = Arc::clone(&route_forward);
            async move {
                let sni = input
                    .peeked
                    .client_hello
                    .ext_server_domain()
                    .map(|d| d.as_str().to_string());
                let table = router.load_full();
                let decision = table.resolve(EdgeProtocol::Quic, sni.as_deref(), false);

                let (is_terminate, target_str, public_only) = match decision {
                    RouteDecision::Terminate {
                        target,
                        host,
                        port,
                        ..
                    } => (true, target.unwrap_or_else(|| format!("{host}:{port}")), false),
                    RouteDecision::Upstream { target, .. } => (false, target, false),
                    RouteDecision::DynamicOrigin { host, port, .. } => {
                        (false, format!("{host}:{port}"), true)
                    }
                    RouteDecision::Drop | RouteDecision::Kestrel => {
                        return Ok::<(), BoxError>(());
                    }
                };

                let empty_blocked: HashSet<IpAddr> = HashSet::new();
                let addrs = match resolver
                    .load_full()
                    .resolve_target(&target_str, 443, public_only, &empty_blocked)
                    .await
                {
                    Ok(a) if !a.is_empty() => a,
                    Ok(_) => {
                        warn!(?sni, %target_str, "QUIC MITM upstream resolved to empty address list");
                        return Ok(());
                    }
                    Err(err) => {
                        warn!(?sni, %target_str, error = %err, "QUIC MITM upstream DNS resolve failed");
                        return Ok(());
                    }
                };

                let upstream = HostWithPort::from(addrs[0]);
                if is_terminate {
                    let bridge = DatagramToProxyBridge::new(terminate, upstream);
                    supervisor
                        .run_connection(async move { bridge.serve(input).await })
                        .await
                        .map_err(Into::into)
                } else {
                    let bridge = DatagramToProxyBridge::new(forward, upstream);
                    bridge.serve(input.input).await.map_err(Into::into)
                }
            }
        });

        let inspect = PeekQuicClientHelloService::new(BoringTlsProvider::new(), route)
            .with_router(ingress.clone())
            .with_fallback(service_fn(move |_input: QuicAssociation| async move {
                Ok::<(), BoxError>(())
            }));

        let admission = QuicAssociationAdmission::try_new(AssociationLimits {
            active: rama::utils::macros::nonzero!(256),
            active_per_source: rama::utils::macros::nonzero!(32),
            sources: rama::utils::macros::nonzero!(1536),
            tuples: rama::utils::macros::nonzero!(2048),
            starts_per_window: rama::utils::macros::nonzero!(512),
            starts_per_source_window: rama::utils::macros::nonzero!(64),
            window: Duration::from_secs(1),
            quarantine: Duration::from_secs(2),
        })
        .map_err(|e| format!("Failed creating QUIC MITM admission limits: {e}"))?;

        let association = QuicAdmissionLayer::new(admission).into_layer(inspect);

        let bind_sa = SocketAddress::from(SocketAddr::from(([127, 0, 0, 1], 0)));
        let listener = UdpPacketSocket::bind(bind_sa)
            .await
            .map_err(|e| format!("Failed binding loopback QUIC MITM socket: {e}"))?;
        let local_addr: SocketAddr = listener
            .local_addr()
            .map_err(|e| format!("Failed reading loopback QUIC MITM local_addr: {e}"))?
            .into();

        let demux = DatagramDemux::new(
            listener,
            DemuxConfig {
                associations: rama::utils::macros::nonzero!(1024),
                queue: rama::utils::macros::nonzero!(64),
                idle_timeout: Duration::from_secs(60),
                bytes: DemuxBytes::new(
                    NonZeroUsize::new(kib(64)).expect("nonzero"),
                    NonZeroUsize::new(kib(64)).expect("nonzero"),
                    NonZeroUsize::new(mib(16)).expect("nonzero"),
                )
                .map_err(|e| format!("Failed configuring QUIC MITM demux bytes: {e}"))?,
            },
        );

        scope.spawn_task(async move {
            if let Err(error) = demux.serve(weak_scope, association).await {
                error!(%error, "QUIC/HTTP3 MITM loopback listener failed");
            }
        });

        info!(
            %local_addr,
            cache_capacity,
            leaf_ttl_days,
            ech_enabled = cfg.ech_enabled,
            "Started live rama QUIC/HTTP3 MITM relay listener"
        );

        Ok(Some(Self {
            _scope: scope,
            ingress,
            has_issuer: true,
            local_addr: Some(local_addr),
            ca_cert_pem: cert_pem.to_string(),
            ca_key_pem: key_pem.to_string(),
            cache_capacity,
            leaf_ttl_days,
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use rcgen::{
        BasicConstraints, CertificateParams, DistinguishedName, DnType, IsCa, KeyPair,
        KeyUsagePurpose, PKCS_ECDSA_P256_SHA256,
    };

    fn make_ca_pem() -> (String, String) {
        let mut params = CertificateParams::default();
        params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
        let mut dn = DistinguishedName::new();
        dn.push(DnType::CommonName, "Mendako QUIC Test CA");
        params.distinguished_name = dn;
        params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign];
        let key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
        let cert = params.self_signed(&key).unwrap();
        (cert.pem(), key.serialize_pem())
    }

    #[test]
    fn builds_quic_mitm_runtime_with_shared_rules_and_roto() {
        let rules = Arc::new(ArcSwap::from_pointee(CompiledRulesEngine::default()));
        let roto = RotoEngine::new();

        // Disabled config returns None cleanly
        assert!(QuicMitmRuntime::build(&MitmConfig::default(), Arc::clone(&rules), roto.clone()).unwrap().is_none());

        let (ca_cert, ca_key) = make_ca_pem();
        let cfg = MitmConfig {
            enabled: true,
            ca_cert_pem: Some(ca_cert),
            ca_key_pem: Some(ca_key),
            leaf_ttl_days: 7,
            leaf_cache_capacity: 64,
            ..MitmConfig::default()
        };
        let rt = QuicMitmRuntime::build(&cfg, rules, roto)
            .expect("QUIC MITM build failed")
            .expect("expected Some(QuicMitmRuntime)");
        assert!(rt.has_issuer);
    }

    #[tokio::test]
    async fn starts_live_quic_mitm_loopback_listener() {
        let rules = Arc::new(ArcSwap::from_pointee(CompiledRulesEngine::default()));
        let roto = RotoEngine::new();
        let router = Arc::new(ArcSwap::from_pointee(
            RouterTable::from_config(crate::config::EdgeConfig::default()).unwrap(),
        ));
        let resolver = Arc::new(ArcSwap::from_pointee(
            EdgeResolver::from_config(&crate::config::DnsResolverConfig::default()).unwrap(),
        ));

        let (ca_cert, ca_key) = make_ca_pem();
        let cfg = MitmConfig {
            enabled: true,
            ca_cert_pem: Some(ca_cert),
            ca_key_pem: Some(ca_key),
            leaf_ttl_days: 7,
            leaf_cache_capacity: 64,
            ..MitmConfig::default()
        };

        let rt = QuicMitmRuntime::start(&cfg, rules, roto, router, resolver)
            .await
            .expect("QUIC MITM start failed")
            .expect("expected Some(QuicMitmRuntime)");
        let addr = rt.local_addr.expect("expected bound loopback UDP addr");
        assert!(addr.ip().is_loopback());
        assert_ne!(addr.port(), 0);
    }
}
