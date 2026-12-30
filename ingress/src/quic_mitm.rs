use std::net::SocketAddr;
use std::num::{NonZeroU64, NonZeroUsize};
use std::sync::Arc;
use std::time::Duration;

use arc_swap::ArcSwap;
use rama::{
    Layer as _, Service,
    error::BoxError,
    graceful::Scope,
    http::{
        layer::{
            compression::{MirrorDecompressed, stream::StreamCompressionLayer},
            decompression::DecompressionLayer,
            map_response_body::MapResponseBodyLayer,
        },
        proxy::{h3::Http3MitmRelay, mitm::DefaultErrorResponse},
    },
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

use crate::config::{BrowserProfile, EdgeProtocol, MitmConfig, RouteDecision, RouterTable};
use crate::mitm::RulesMiddlewareLayer;
use crate::tls_policy::{TlsPolicy, require_ech};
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
    pub(crate) policy: TlsPolicy,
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
            RulesMiddlewareLayer::new(rules, roto),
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
            policy: TlsPolicy::from(cfg),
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
        mirror_suffix: Arc<ArcSwap<Option<String>>>,
        browser_profile: Arc<ArcSwap<BrowserProfile>>,
        router: Arc<ArcSwap<RouterTable>>,
        resolver: Arc<ArcSwap<EdgeResolver>>,
    ) -> Result<Option<Self>, String> {
        Self::start_with_egress_tls(
            cfg,
            rules,
            roto,
            mirror_suffix,
            browser_profile,
            router,
            resolver,
            TlsClientConfig::default_http(),
        )
        .await
    }

    pub(crate) async fn start_with_egress_tls(
        cfg: &MitmConfig,
        rules: Arc<ArcSwap<CompiledRulesEngine>>,
        roto: RotoEngine,
        mirror_suffix: Arc<ArcSwap<Option<String>>>,
        browser_profile: Arc<ArcSwap<BrowserProfile>>,
        router: Arc<ArcSwap<RouterTable>>,
        resolver: Arc<ArcSwap<EdgeResolver>>,
        egress_tls: TlsClientConfig,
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
            MapResponseBodyLayer::new_boxed_streaming_body(),
            StreamCompressionLayer::new()
                .with_compress_predicate(MirrorDecompressed::new())
                .with_enforce_not_acceptable(false),
            RulesMiddlewareLayer::new(rules, roto)
                .with_mirror_suffix(mirror_suffix)
                .with_browser_profile(browser_profile),
            MapResponseBodyLayer::new_boxed_streaming_body(),
            DecompressionLayer::new()
                .with_insert_accept_encoding_header(false)
                .with_tolerate_decode_errors(true),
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

        let policy = TlsPolicy::from(cfg);
        let mut egress_tls = egress_tls;
        policy.configure_groups(&mut egress_tls);
        egress_tls.set_encrypted_client_hello(false);
        let terminate_scope = weak_scope.clone();
        let migration = ingress.clone();
        // Keep the certificate cache and migration registry shared, but never
        // share a target's ECH keys with another QUIC connection.
        let terminate = Arc::new(move |config| {
            Arc::new(QuicMitmRelay::new(
                cached_issuer.clone(),
                terminate_scope.clone(),
                config,
                VarInt::from_u32(QUIC_MITM_FAILURE_CODE),
            )
            .with_migration_ingress(migration.clone())
            .into_layer(
                AlpnRouter::new(ApplicationProtocol::HTTP_3, h3_relay.clone())
                    .with_fallback(QuicRelay::new(VarInt::from_u32(QUIC_MITM_FAILURE_CODE))),
            ))
        });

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
            let tls = egress_tls.clone();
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

                let addrs = match resolver
                    .load_full()
                    .resolve_target(&target_str, 443, public_only, &table.blocked_origin_ips)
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
                    if policy.ech && let Some(host) = sni.as_deref() {
                        let port = addrs[0].port();
                        if let Some(bytes) = resolver.load_full().ech_config(host, port).await.map_err(BoxError::from)? {
                            let target = format!("{host}:{port}").parse::<HostWithPort>()?;
                            require_ech(tls.as_extensions(), target, bytes);
                        }
                    }
                    let bridge = DatagramToProxyBridge::new(terminate(tls), upstream);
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

        // Note: udp_proxy forwards all Terminate QUIC flows over loopback (127.0.0.1),
        // so raise per-source limits well above 32/64 while keeping global > per-source
        // to satisfy rama's anti-starvation check.
        let admission = QuicAssociationAdmission::try_new(AssociationLimits {
            active: rama::utils::macros::nonzero!(512),
            active_per_source: rama::utils::macros::nonzero!(256),
            sources: rama::utils::macros::nonzero!(3072),
            tuples: rama::utils::macros::nonzero!(4096),
            starts_per_window: rama::utils::macros::nonzero!(1024),
            starts_per_source_window: rama::utils::macros::nonzero!(512),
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
            policy: TlsPolicy::from(cfg),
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
            RouterTable::compile(crate::config::EdgeConfig::default()).unwrap(),
        ));
        let resolver = Arc::new(ArcSwap::from_pointee(
            EdgeResolver::new(&crate::config::DnsResolverConfig::default()).unwrap(),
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

        let rt = QuicMitmRuntime::start(
            &cfg,
            rules,
            roto,
            Arc::new(ArcSwap::from_pointee(None)),
            Arc::new(ArcSwap::from_pointee(BrowserProfile::Default)),
            router,
            resolver,
        )
            .await
            .expect("QUIC MITM start failed")
            .expect("expected Some(QuicMitmRuntime)");
        let addr = rt.local_addr.expect("expected bound loopback UDP addr");
        assert!(addr.ip().is_loopback());
        assert_ne!(addr.port(), 0);
    }

    #[tokio::test]
    #[ignore = "Requires CURL_ECH_BIN with HTTP/3 support (runs in CI rust-check)"]
    async fn http3_mitm_with_real_curl_h3() {
        use std::collections::HashMap;
        use std::convert::Infallible;
        use std::process::Command;

        use rama::crypto::pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer};
        use rama::graceful::WeakScope;
        use rama::http::{Body, Request, Response, StatusCode, server::HttpServer};
        use rama::quic::{Endpoint, ServerConfig, TransportConfig, tls::TlsOptions};
        use rama::tls::server::{ServerAuthData, TlsServerConfig};

        use crate::rules::ProxyRuleConfig;

        let curl_bin = std::env::var("CURL_ECH_BIN")
            .unwrap_or_else(|_| "/usr/local/bin/curl-ech".to_string());
        assert!(
            std::path::Path::new(&curl_bin).exists(),
            "CURL_ECH_BIN '{curl_bin}' does not exist"
        );

        // 1. Generate MITM Intermediate CA + origin cert for h3.mitm.test
        let (ca_cert_pem, ca_key_pem) = make_ca_pem();
        let ca_path = std::env::temp_dir().join(format!(
            "mendako-h3-mitm-ca-{}.pem",
            std::process::id()
        ));
        std::fs::write(&ca_path, &ca_cert_pem).expect("write temp H3 CA cert");

        let origin_params = CertificateParams::new(vec!["h3.mitm.test".to_string()]).unwrap();
        let origin_key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
        let origin_cert = origin_params.self_signed(&origin_key).unwrap();
        let origin_cert_der = CertificateDer::from(origin_cert.der().to_vec());
        let origin_key_der =
            PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(origin_key.serialize_der()));

        // 2. Start a real HTTP/3 upstream server using rama
        let h3_scope = Scope::new().with_grace(Duration::from_secs(5));
        let h3_weak = h3_scope.clone_weak();
        let auth = ServerAuthData {
            cert_chain: vec![origin_cert_der.clone()],
            private_key: origin_key_der,
            ocsp: None,
        };
        use rama::extensions::ExtensionsRef;
        use rama::tls::boring::server::BoringServerConfigExt;
        use crate::ech::{generate_ech_key, base64_decode, build_ech_server_keys};
        let key = generate_ech_key("public.test", 9).unwrap();
        let keys = build_ech_server_keys(
            &base64_decode(&key.ech_config_base64).unwrap(),
            &base64_decode(&key.private_key_base64).unwrap(),
        ).unwrap();
        let tls = TlsServerConfig::new()
            .with_ech_keys(keys)
            .with_server_auth(auth)
            .with_alpn([ApplicationProtocol::HTTP_3].into_iter().collect());
        let h3_server = HttpServer::new_http3(h3_weak.clone());
        let mut transport = TransportConfig::default();
        h3_server.http3().configure_transport(&mut transport).unwrap();
        let mut server_cfg =
            ServerConfig::try_from_rama_tls_with_provider(&tls, TlsOptions::default(), &BoringTlsProvider::new()).unwrap();
        server_cfg.set_transport_config(Arc::new(transport));
        let endpoint = Endpoint::build(WeakScope::detached())
            .with_server_config(server_cfg)
            .bind_address(SocketAddress::from(SocketAddr::from(([127, 0, 0, 1], 0))))
            .await
            .expect("bind HTTP/3 upstream endpoint");
        let upstream_port = SocketAddr::from(endpoint.local_addr().unwrap()).port();

        let svc = h3_server.service(service_fn(|_req: Request| async move {
            Ok::<_, Infallible>(
                Response::builder()
                    .status(StatusCode::OK)
                    .header("content-type", "text/plain")
                    .body(Body::from("H3_UPSTREAM_OK"))
                    .unwrap(),
            )
        }));
        h3_scope.spawn_task(async move {
            while let Some(incoming) = endpoint.accept().await {
                let svc = svc.clone();
                tokio::spawn(async move {
                    if let Ok(conn) = incoming.await {
                        let hellos = rama::tls::server::ServerClientHellos::from_extensions(conn.extensions());
                        assert_eq!(hellos.ech_accepted(), Some(true));
                        let _ = svc.serve(conn).await;
                    }
                });
            }
        });

        // 3. Configure QuicMitmRuntime with a rule injecting x-mendako-h3-mitm: 1
        let mut set_resp = HashMap::new();
        set_resp.insert("x-mendako-h3-mitm".to_string(), "1".to_string());
        let rules = Arc::new(ArcSwap::from_pointee(CompiledRulesEngine::compile(
            &[ProxyRuleConfig {
                id: "r-h3".into(),
                name: "h3-mitm-header".into(),
                enabled: true,
                priority: 1,
                host_pattern: r"h3\.mitm\.test$".into(),
                set_response_headers: Some(set_resp),
                ..Default::default()
            }],
            &[],
        )));
        let roto = RotoEngine::new();
        let edge_cfg: crate::config::EdgeConfig = serde_json::from_value(serde_json::json!({
            "schema_version": 2,
            "sni_routes": [{
                "id": "r-h3-term",
                "name": "H3 Terminate",
                "enabled": true,
                "pattern": ".mitm.test",
                "protocols": ["quic"],
                "target": format!("127.0.0.1:{upstream_port}"),
                "mode": "terminate"
            }]
        }))
        .unwrap();
        let router = Arc::new(ArcSwap::from_pointee(RouterTable::compile(edge_cfg).unwrap()));
        let (dns, dns_task) = crate::resolver::ech_test_server(
            format!("_{upstream_port}._https.h3.mitm.test"),
            base64_decode(&key.ech_config_list_base64).unwrap(),
        ).await;
        let resolver = Arc::new(ArcSwap::from_pointee(dns));

        let egress_tls = TlsClientConfig::new()
            .try_with_server_trust_anchors(vec![origin_cert_der])
            .expect("configure H3 upstream trust anchor");
        let mitm_cfg = MitmConfig {
            ech_client_enabled: true,
            enabled: true,
            ca_cert_pem: Some(ca_cert_pem),
            ca_key_pem: Some(ca_key_pem),
            leaf_ttl_days: 7,
            leaf_cache_capacity: 64,
            ..MitmConfig::default()
        };

        let quic_rt = QuicMitmRuntime::start_with_egress_tls(
            &mitm_cfg,
            Arc::clone(&rules),
            roto.clone(),
            Arc::new(ArcSwap::from_pointee(None)),
            Arc::new(ArcSwap::from_pointee(BrowserProfile::Default)),
            Arc::clone(&router),
            Arc::clone(&resolver),
            egress_tls,
        )
        .await
        .expect("start QuicMitmRuntime")
        .expect("expected Some(QuicMitmRuntime)");
        let quic_mitm_addr = quic_rt.local_addr.expect("loopback QUIC MITM addr");

        // 4. Hit QuicMitmRuntime directly with real curl --http3-only --cacert (no -k!)
        let resolve = format!("h3.mitm.test:{}:127.0.0.1", quic_mitm_addr.port());
        let url = format!("https://h3.mitm.test:{}/", quic_mitm_addr.port());
        let out = tokio::task::spawn_blocking(move || {
            Command::new(&curl_bin)
                .args([
                    "-v",
                    "-i",
                    "-sS",
                    "--noproxy",
                    "*",
                    "--max-time",
                    "10",
                    "--http3-only",
                    "--cacert",
                    ca_path.to_str().unwrap(),
                    "--resolve",
                    &resolve,
                    &url,
                ])
                .output()
                .expect("failed to execute curl-ech --http3-only")
        })
        .await
        .unwrap();

        let stdout = String::from_utf8_lossy(&out.stdout);
        let stderr = String::from_utf8_lossy(&out.stderr);
        println!("=== curl-ech HTTP/3 MITM stdout ===\n{stdout}");
        println!("=== curl-ech HTTP/3 MITM stderr ===\n{stderr}");

        assert!(
            out.status.success(),
            "curl-ech --http3-only failed (exit {:?}):\n{stderr}",
            out.status.code()
        );
        assert!(
            stdout.contains("HTTP/3 200"),
            "Expected HTTP/3 200 response, got:\n{stdout}"
        );
        assert!(
            stdout.to_ascii_lowercase().contains("x-mendako-h3-mitm: 1"),
            "Expected MITM-injected header x-mendako-h3-mitm: 1, got:\n{stdout}"
        );
        assert!(
            stdout.contains("H3_UPSTREAM_OK"),
            "Expected H3_UPSTREAM_OK body, got:\n{stdout}"
        );

        let _ = std::fs::remove_file(
            std::env::temp_dir().join(format!("mendako-h3-mitm-ca-{}.pem", std::process::id())),
        );
        tokio::time::timeout(Duration::from_secs(2), dns_task).await.unwrap().unwrap();
        drop(quic_rt);
        drop(h3_scope);
    }
}
