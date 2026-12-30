use std::io;
use std::net::SocketAddr;
use std::num::NonZeroU64;
use std::pin::Pin;
use std::sync::Arc;
use std::task::{Context, Poll};
use std::time::Duration;

use arc_swap::ArcSwap;
use tokio::io::{AsyncRead, AsyncWrite, AsyncWriteExt, ReadBuf};
use tokio_util::sync::CancellationToken;
use rama::{
    Layer, Service, ServiceInput,
    crypto::pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer},
    error::BoxError,
    graceful::Scope,
    http::{
        Body, HeaderName, HeaderValue, Request, Response, StatusCode,
        body::util::BodyExt,
        header::{CACHE_CONTROL, CONTENT_LENGTH, CONTENT_TYPE, HOST, LOCATION, SET_COOKIE, USER_AGENT},
        layer::{
            compression::{MirrorDecompressed, stream::StreamCompressionLayer},
            decompression::DecompressionLayer,
            map_response_body::MapResponseBodyLayer,
        },
        proxy::mitm::{DefaultErrorResponse, HttpMitmRelay},
    },
    io::BridgeIo,
    layer::{ArcLayer, ConsumeErrLayer, MapOutputLayer},
    net::{http::server::HttpPeekRouter, proxy::IoForwardService, tls::ApplicationProtocol, uri::Uri},
    service::BoxService,
    tls::{
        boring::{
            core::{
                pkey::PKey,
                ssl::{NameType, SslConnector, SslMethod, SslVerifyMode, SslVersion},
                tokio::connect as boring_connect,
                x509::X509,
            },
            proxy::{
                TlsMitmRelay,
                cert_issuer::{BoringMitmCertIssuerCacheConfig, InMemoryBoringMitmCertIssuer},
            },
            server::{
                BoringServerConfigExt, EchServerKeys, ServerCertIssuerData,
                TlsAcceptorService,
            },
        },
        server::{
            CertificateIdentity, CertificateIssuanceContext, DynamicCertIssuer,
            PeekTlsClientHelloService, ServerAuthData, TlsServerConfig,
        },
    },
};
use tokio::net::TcpStream;
use tracing::info;

use rama::extensions::ExtensionsRef;
use crate::tls_policy::{TlsPolicy, require_ech};
use crate::auth::ClientAuthStore;
use crate::certs::LeafCertStore;
use crate::config::{BrowserProfile, EdgeProtocol, MitmConfig, RouteDecision, RouteTargetMode, RouterTable};
use crate::ech::build_ech_server_keys_from_config;
use crate::mirror::{
    parse_mirror_host, rewrite_mirror_body_links, rewrite_mirror_location,
    scope_set_cookie_to_mirror,
};
use crate::quic_mitm::QuicMitmRuntime;
use crate::resolver::EdgeResolver;
use crate::roto_engine::{RotoDecision, RotoEngine};
use crate::rules::{
    CompiledProxyRule, CompiledRulesEngine, InjectPosition, ProxyRuleAction,
    inject_scripts_into_html_with_assets,
};

type MitmBridge = BridgeIo<ServiceInput<PrefixedTcpStream>, ServiceInput<TcpStream>>;
type MitmBoxService = BoxService<MitmBridge, (), BoxError>;

/// Replays bytes already consumed by `peek_protocol_header` (e.g. TLS ClientHello)
/// before delegating subsequent reads to the underlying `TcpStream`.
pub struct PrefixedTcpStream {
    prefix: Vec<u8>,
    offset: usize,
    inner: TcpStream,
}

impl PrefixedTcpStream {
    pub fn new(prefix: Vec<u8>, inner: TcpStream) -> Self {
        Self {
            prefix,
            offset: 0,
            inner,
        }
    }
}

impl AsyncRead for PrefixedTcpStream {
    fn poll_read(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        if self.offset < self.prefix.len() {
            let remaining = &self.prefix[self.offset..];
            let to_copy = remaining.len().min(buf.remaining());
            buf.put_slice(&remaining[..to_copy]);
            self.offset += to_copy;
            return Poll::Ready(Ok(()));
        }
        Pin::new(&mut self.inner).poll_read(cx, buf)
    }
}

impl AsyncWrite for PrefixedTcpStream {
    fn poll_write(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &[u8],
    ) -> Poll<io::Result<usize>> {
        Pin::new(&mut self.inner).poll_write(cx, buf)
    }

    fn poll_flush(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.inner).poll_flush(cx)
    }

    fn poll_shutdown(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.inner).poll_shutdown(cx)
    }
}

struct ActiveMitm {
    policy: TlsPolicy,
    _scope: Scope,
    service: MitmBoxService,
    ca_cert_pem: String,
    ca_key_pem: String,
    cache_capacity: usize,
    leaf_ttl_days: u32,
}

/// Manages the in-memory `rama` BoringSSL TLS/HTTP MITM relay pipeline.
/// Rebuilds atomically whenever the Intermediate CA, cache config, or clear request arrives.
/// Rules and JS assets hot-reload lock-free via `ArcSwap<CompiledRulesEngine>`.
pub struct MitmRuntime {
    active: ArcSwap<Option<ActiveMitm>>,
    quic_mitm: ArcSwap<Option<Arc<QuicMitmRuntime>>>,
    ech_keys: ArcSwap<Option<Arc<EchServerKeys>>>,
    mirror_suffix: Arc<ArcSwap<Option<String>>>,
    browser_profile: Arc<ArcSwap<BrowserProfile>>,
    certs: LeafCertStore,
    rules: Arc<ArcSwap<CompiledRulesEngine>>,
    roto: RotoEngine,
    last_cfg: std::sync::Mutex<Option<MitmConfig>>,
}

impl Default for MitmRuntime {
    fn default() -> Self {
        Self::new()
    }
}

impl MitmRuntime {
    pub fn new() -> Self {
        Self::new_with_certs(LeafCertStore::new())
    }

    pub fn new_with_certs(certs: LeafCertStore) -> Self {
        Self {
            active: ArcSwap::from_pointee(None),
            quic_mitm: ArcSwap::from_pointee(None),
            ech_keys: ArcSwap::from_pointee(None),
            mirror_suffix: Arc::new(ArcSwap::from_pointee(None)),
            browser_profile: Arc::new(ArcSwap::from_pointee(BrowserProfile::Default)),
            certs,
            rules: Arc::new(ArcSwap::from_pointee(CompiledRulesEngine::default())),
            roto: RotoEngine::new(),
            last_cfg: std::sync::Mutex::new(None),
        }
    }

    pub fn quic_mitm_addr(&self) -> Option<SocketAddr> {
        self.quic_mitm
            .load()
            .as_ref()
            .as_ref()
            .and_then(|rt| rt.local_addr)
    }

    /// Starts or reloads the loopback `rama` QUIC/HTTP3 MITM listener.
    /// Must be called from inside an active Tokio runtime.
    pub async fn configure_quic(
        &self,
        cfg: &MitmConfig,
        router: &Arc<ArcSwap<RouterTable>>,
        resolver: &Arc<ArcSwap<EdgeResolver>>,
    ) -> Result<(), String> {
        if !cfg.enabled {
            self.quic_mitm.store(Arc::new(None));
            return Ok(());
        }
        let cert_pem = cfg.ca_cert_pem.as_deref().map(str::trim).unwrap_or("");
        let key_pem = cfg.ca_key_pem.as_deref().map(str::trim).unwrap_or("");
        if cert_pem.is_empty() || key_pem.is_empty() {
            self.quic_mitm.store(Arc::new(None));
            return Ok(());
        }
        let cache_capacity = cfg.leaf_cache_capacity.clamp(64, 65_536);
        let leaf_ttl_days = cfg.leaf_ttl_days.clamp(1, 30);

        if let Some(existing) = self.quic_mitm.load().as_ref()
            && existing.policy == TlsPolicy::from(cfg)
            && existing.ca_cert_pem == cert_pem
            && existing.ca_key_pem == key_pem
            && existing.cache_capacity == cache_capacity
            && existing.leaf_ttl_days == leaf_ttl_days
        {
            return Ok(());
        }

        self.rebuild_quic(cfg, router, resolver).await
    }

    pub(crate) async fn rebuild_quic(
        &self,
        cfg: &MitmConfig,
        router: &Arc<ArcSwap<RouterTable>>,
        resolver: &Arc<ArcSwap<EdgeResolver>>,
    ) -> Result<(), String> {
        if !cfg.enabled {
            self.quic_mitm.store(Arc::new(None));
            return Ok(());
        }
        let started = QuicMitmRuntime::start(
            cfg,
            Arc::clone(&self.rules),
            self.roto.clone(),
            Arc::clone(&self.mirror_suffix),
            Arc::clone(&self.browser_profile),
            Arc::clone(router),
            Arc::clone(resolver),
        )
        .await?;
        self.quic_mitm.store(Arc::new(started.map(Arc::new)));
        Ok(())
    }

    pub fn has_ech_keys(&self) -> bool {
        self.ech_keys.load().is_some()
    }

    pub fn ech_keys(&self) -> Option<Arc<EchServerKeys>> {
        self.ech_keys.load_full().as_ref().clone()
    }

    pub fn roto_engine(&self) -> &RotoEngine {
        &self.roto
    }

    pub fn update_rules(&self, engine: CompiledRulesEngine) {
        self.rules.store(Arc::new(engine));
    }

    pub fn rules_engine(&self) -> Arc<CompiledRulesEngine> {
        self.rules.load_full()
    }

    pub fn is_ready(&self) -> bool {
        self.active.load().is_some()
    }

    pub fn configure(&self, cfg: &MitmConfig) -> Result<(), String> {
        if let Ok(mut g) = self.last_cfg.lock() {
            *g = Some(cfg.clone());
        }

        self.mirror_suffix.store(Arc::new(
            cfg.mirror_domain_suffix
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(|s| s.to_string()),
        ));
        self.browser_profile
            .store(Arc::new(cfg.egress_browser_profile));

        self.certs.configure(cfg)?;

        // Load & validate server-side ECH keys into RAM regardless of whether MITM CA changed.
        match build_ech_server_keys_from_config(cfg) {
            Ok(Some(keys)) => {
                self.ech_keys.store(Arc::new(Some(keys)));
                info!(
                    public_name = ?cfg.ech_public_name,
                    "Loaded validated BoringSSL ECH server keys into RAM"
                );
            }
            Ok(None) => {
                self.ech_keys.store(Arc::new(None));
            }
            Err(err) => {
                return Err(format!("Failed loading ECH server keys: {err}"));
            }
        }

        if !cfg.enabled {
            self.active.store(Arc::new(None));
            return Ok(());
        }

        let cert_pem = match cfg.ca_cert_pem.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
            Some(s) => s,
            None => {
                return Err("MITM is enabled without an intermediate CA certificate".into());
            }
        };
        let key_pem = match cfg.ca_key_pem.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
            Some(s) => s,
            None => {
                return Err("MITM is enabled without an intermediate CA private key".into());
            }
        };

        let cache_capacity = cfg.leaf_cache_capacity.clamp(64, 65_536);
        let leaf_ttl_days = cfg.leaf_ttl_days.clamp(1, 30);

        if let Some(existing) = self.active.load().as_ref()
            && existing.policy == TlsPolicy::from(cfg)
            && existing.ca_cert_pem == cert_pem
            && existing.ca_key_pem == key_pem
            && existing.cache_capacity == cache_capacity
            && existing.leaf_ttl_days == leaf_ttl_days
        {
            return Ok(());
        }

        let built = build_active_mitm(
            TlsPolicy::from(cfg),
            cert_pem,
            key_pem,
            cache_capacity,
            leaf_ttl_days,
            Arc::clone(&self.rules),
            self.roto.clone(),
            Arc::clone(&self.mirror_suffix),
            Arc::clone(&self.browser_profile),
        )?;
        self.active.store(Arc::new(Some(built)));
        info!(
            cache_capacity,
            leaf_ttl_days,
            "Initialized rama BoringSSL MITM relay (Intermediate CA in RAM)"
        );
        Ok(())
    }

    /// Drop and rebuild the active `rama` MITM relay so both issuer cert cache
    /// and acceptor SSL_CTX cache are completely cleared.
    pub fn clear_cache(&self) -> Result<(), String> {
        let cfg_opt = self.last_cfg.lock().ok().and_then(|g| g.clone());
        if let Some(cfg) = cfg_opt
            && cfg.enabled
            && let (Some(cert_pem), Some(key_pem)) = (
                cfg.ca_cert_pem.as_deref().map(str::trim).filter(|s| !s.is_empty()),
                cfg.ca_key_pem.as_deref().map(str::trim).filter(|s| !s.is_empty()),
            )
        {
            let built = build_active_mitm(
                TlsPolicy::from(&cfg),
                cert_pem,
                key_pem,
                cfg.leaf_cache_capacity.clamp(64, 65_536),
                cfg.leaf_ttl_days.clamp(1, 30),
                Arc::clone(&self.rules),
                self.roto.clone(),
                Arc::clone(&self.mirror_suffix),
                Arc::clone(&self.browser_profile),
            )?;
            self.active.store(Arc::new(Some(built)));
            info!("Rebuilt rama TCP MITM relay");
        }
        Ok(())
    }

    #[cfg(test)]
    async fn relay_tcp(
        &self, client: TcpStream, initial_bytes: Vec<u8>, upstream: TcpStream, trusted_pem: &str,
    ) -> Result<(), String> {
        let der = X509::from_pem(trusted_pem.as_bytes()).unwrap().to_der().unwrap();
        crate::tls_policy::TEST_ANCHOR.scope(der, self.relay_to_origin(client, initial_bytes, upstream, None)).await
    }

    pub async fn relay_to_origin(
        &self,
        client: TcpStream,
        initial_bytes: Vec<u8>,
        upstream: TcpStream,
        origin: Option<(&EdgeResolver, &str, u16)>,
    ) -> Result<(), String> {
        let guard = self.active.load_full();
        let active = guard.as_ref().as_ref().ok_or_else(|| {
            "MITM relay is not ready (enable MITM and issue Intermediate CA)".to_string()
        })?;

        let prefixed_client = PrefixedTcpStream::new(initial_bytes, client);
        let bridge = BridgeIo::io(ServiceInput::new(prefixed_client), ServiceInput::new(upstream));
        if active.policy.ech
            && let Some((resolver, host, port)) = origin
            && let Some(config) = resolver.ech_config(host, port).await?
        {
            require_ech(bridge.extensions(), format!("{host}:{port}").parse().map_err(|_| "Invalid ECH target")?, config);
        }
        active
            .service
            .serve(bridge)
            .await
            .map_err(|e| e.to_string())
    }

    /// Decrypts an incoming outer-ECH TLS ClientHello using BoringSSL `EchServerKeys`,
    /// dynamically issues a leaf cert for the decrypted `inner_sni` from the Intermediate CA
    /// in RAM, resolves the real route for `inner_sni`, connects upstream over TLS, and
    /// relays decrypted HTTP/1.1 or HTTP/2 traffic bidirectionally.
    pub async fn relay_ech_tcp(
        &self,
        client: TcpStream,
        initial_bytes: Vec<u8>,
        peer_addr: SocketAddr,
        local_addr: SocketAddr,
        auth: &ClientAuthStore,
        router: &Arc<ArcSwap<RouterTable>>,
        resolver: &Arc<ArcSwap<EdgeResolver>>,
        cancel: &CancellationToken,
    ) -> Result<EchRelayOutcome, String> {
        let Some(ech_keys) = self.ech_keys() else {
            return Err("ECH server keys are not loaded".to_string());
        };
        if !self.certs.has_ca() {
            return Err("MITM Intermediate CA is not configured for ECH leaf signing".to_string());
        }

        let issuer = StoreDynamicCertIssuer {
            certs: self.certs.clone(),
        };
        let policy = TlsPolicy::from(&router.load().config.mitm);
        let tls_cfg = TlsServerConfig::new()
            .with_supported_versions(vec![rama::tls::ProtocolVersion::TLSv1_3])
            .with_supported_groups(policy.groups())
            .with_ech_keys(ech_keys)
            .with_alpn([ApplicationProtocol::HTTP_2, ApplicationProtocol::HTTP_11].into_iter().collect())
            .with_cert_issuer(ServerCertIssuerData::new(issuer));
        let acceptor = TlsAcceptorService::new(tls_cfg, CaptureTlsStreamService, true);

        let prefixed = PrefixedTcpStream::new(initial_bytes, client);
        let mut client_tls = tokio::select! {
            res = acceptor.serve(ServiceInput::new(prefixed)) => {
                res.map_err(|e| format!("ECH TLS accept failed: {e}"))?
            }
            _ = cancel.cancelled() => {
                return Err("Cancelled during ECH TLS handshake".to_string());
            }
        };

        let ech_accepted = client_tls.ssl_ref().ech_accepted();
        let inner_sni = client_tls
            .ssl_ref()
            .servername(NameType::HOST_NAME)
            .map(|s| s.to_string());

        if !ech_accepted {
            let _ = client_tls.shutdown().await;
            return Ok(EchRelayOutcome {
                inner_sni,
                target: "ech_rejected".to_string(),
                rule: "ech_terminate".to_string(),
                status: "ech_rejected",
            });
        }

        let host_for_route = inner_sni.clone().ok_or_else(|| {
            "ECH accepted but decrypted ClientHelloInner has no SNI".to_string()
        })?;

        let table = router.load_full();
        let decision = table.resolve(EdgeProtocol::Tls, Some(&host_for_route), false);
        let (
            rule_name,
            target_str,
            mode,
            outbound_bind,
            connect_timeout_secs,
            public_only,
            require_auth,
        ) = match decision {
            RouteDecision::Drop => {
                let _ = client_tls.shutdown().await;
                return Ok(EchRelayOutcome {
                    inner_sni: Some(host_for_route),
                    target: "drop".to_string(),
                    rule: "drop".to_string(),
                    status: "dropped",
                });
            }
            RouteDecision::Terminate {
                rule_name,
                target,
                host,
                port,
                outbound_bind,
                connect_timeout_secs,
                require_auth,
                ..
            } => (
                rule_name,
                target.unwrap_or_else(|| format!("{host}:{port}")),
                RouteTargetMode::Terminate,
                outbound_bind,
                connect_timeout_secs.max(1),
                false,
                require_auth,
            ),
            RouteDecision::Upstream {
                rule_name,
                target,
                mode,
                outbound_bind,
                connect_timeout_secs,
                require_auth,
                ..
            } => (
                rule_name,
                target,
                mode,
                outbound_bind,
                connect_timeout_secs.max(1),
                false,
                require_auth,
            ),
            RouteDecision::DynamicOrigin {
                rule_name,
                host,
                port,
                outbound_bind,
                connect_timeout_secs,
                require_auth,
                ..
            } => (
                rule_name,
                format!("{host}:{port}"),
                RouteTargetMode::Direct,
                outbound_bind,
                connect_timeout_secs.max(1),
                true,
                require_auth,
            ),
            RouteDecision::Kestrel => (
                "kestrel".to_string(),
                table.config.listeners.kestrel_https.clone(),
                RouteTargetMode::Kestrel,
                None,
                5,
                false,
                false,
            ),
        };

        if require_auth
            && !auth.is_authorized(
                peer_addr.ip(),
                local_addr.ip(),
                local_addr.port(),
                Some(host_for_route.as_str()),
            )
        {
            let _ = client_tls.shutdown().await;
            return Ok(EchRelayOutcome {
                inner_sni: Some(host_for_route),
                target: target_str,
                rule: rule_name,
                status: "unauthorized",
            });
        }

        let connect_timeout = Duration::from_secs(connect_timeout_secs);
        let addrs = resolver
            .load_full()
            .resolve_target(&target_str, 443, public_only, &table.blocked_origin_ips)
            .await
            .map_err(|e| format!("ECH upstream DNS resolve failed for '{target_str}': {e}"))?;
        let mut upstream_tcp =
            connect_tcp_happy_eyeballs_ech(&addrs, outbound_bind.as_deref(), connect_timeout)
                .await
                .map_err(|e| format!("ECH upstream TCP connect failed for '{target_str}': {e}"))?;

        if mode == RouteTargetMode::Socks5 {
            let dst_port = if local_addr.port() > 0 {
                local_addr.port()
            } else {
                443
            };
            tokio::time::timeout(
                Duration::from_secs(30),
                crate::handlers::socks5::socks5_connect_domain(
                    &mut upstream_tcp,
                    &host_for_route,
                    dst_port,
                ),
            )
            .await
            .map_err(|_| format!("ECH SOCKS5 handshake timed out via '{target_str}'"))?
            .map_err(|e| format!("ECH SOCKS5 connect failed via '{target_str}': {e}"))?;
        }

        let mut conn_builder = SslConnector::builder(SslMethod::tls())
            .map_err(|e| format!("BoringSSL connector builder failed: {e}"))?;
        // In production verify upstream TLS cert unless explicitly running local loopback test.
        #[cfg(test)]
        conn_builder.set_verify(SslVerifyMode::NONE);
        #[cfg(not(test))]
        let _ = SslVerifyMode::NONE;
        let ech = if policy.ech {
            let port = if mode == RouteTargetMode::Socks5 { 443 } else { upstream_tcp.peer_addr().map_err(|e| e.to_string())?.port() };
            resolver.load_full().ech_config(&host_for_route, port).await?
        } else {
            None
        };
        let minimum = if policy.min == crate::config::MinTlsVersion::Tls13 || ech.is_some() {
            SslVersion::TLS1_3
        } else {
            SslVersion::TLS1_2
        };
        let alpn = client_tls.ssl_ref().selected_alpn_protocol().map(Vec::from);
        if let Some(proto) = &alpn {
            let mut wire = vec![proto.len() as u8];
            wire.extend_from_slice(proto);
            conn_builder.set_alpn_protos(&wire).map_err(|e| e.to_string())?;
        }
        conn_builder
            .set_min_proto_version(Some(minimum))
            .map_err(|e| format!("Failed setting upstream min TLS version: {e}"))?;
        let connector = conn_builder.build();
        let mut client_cfg = connector
            .configure()
            .map_err(|e| format!("BoringSSL connector configure failed: {e}"))?
            .verify_hostname(cfg!(not(test)));

        use rama::tls::boring::core::ssl::SslCurve;
        let mut curves = vec![SslCurve::X25519, SslCurve::SECP256R1, SslCurve::SECP384R1];
        if policy.hybrid {
            curves.insert(0, SslCurve::X25519_MLKEM768);
        }
        client_cfg.set_curves(&curves).map_err(|e| e.to_string())?;
        if let Some(list) = &ech {
            client_cfg.set_ech_config_list(list).map_err(|e| e.to_string())?;
        }
        let upstream_tls = tokio::time::timeout(
            connect_timeout,
            boring_connect(client_cfg, Some(&host_for_route), upstream_tcp),
        )
        .await
        .map_err(|_| format!("ECH upstream TLS handshake timeout for '{host_for_route}'"))?
        .map_err(|e| format!("ECH upstream TLS handshake failed for '{host_for_route}': {e}"))?;

        if ech.is_some() && !upstream_tls.ssl().ech_accepted() {
            return Err("Upstream rejected ECH".into());
        }
        if alpn.as_deref() == Some(b"h2") && upstream_tls.ssl().selected_alpn_protocol() != Some(b"h2") {
            return Err("Origin did not negotiate HTTP/2".into());
        }
        let scope = Scope::new().with_grace(Duration::from_secs(15));
        let weak_scope = scope.clone_weak();
        let http_mitm_relay = HttpMitmRelay::new(weak_scope.clone()).with_http_middleware((
            ConsumeErrLayer::trace_as_debug().with_response(DefaultErrorResponse::new()),
            MapResponseBodyLayer::new_boxed_streaming_body(),
            StreamCompressionLayer::new()
                .with_compress_predicate(MirrorDecompressed::new())
                .with_enforce_not_acceptable(false),
            RulesMiddlewareLayer::new(Arc::clone(&self.rules), self.roto.clone())
                .with_mirror_suffix(Arc::clone(&self.mirror_suffix))
                .with_browser_profile(Arc::clone(&self.browser_profile)),
            MapResponseBodyLayer::new_boxed_streaming_body(),
            DecompressionLayer::new()
                .with_insert_accept_encoding_header(false)
                .with_tolerate_decode_errors(true),
            ArcLayer::new(),
        ));
        let maybe_http_relay = HttpPeekRouter::new(http_mitm_relay).with_fallback(
            MapOutputLayer::new(drop).into_layer(IoForwardService::new(weak_scope)),
        );

        let bridge = BridgeIo::io(ServiceInput::new(client_tls), ServiceInput::new(upstream_tls));
        let relay_res = tokio::select! {
            res = maybe_http_relay.serve(bridge) => res.map(|_| ()).map_err(|e| e.to_string()),
            _ = cancel.cancelled() => Ok(()),
        };
        if let Err(err) = relay_res {
            return Err(format!("ECH HTTP MITM relay ended with error: {err}"));
        }

        Ok(EchRelayOutcome {
            inner_sni: Some(host_for_route),
            target: target_str,
            rule: rule_name,
            status: "ech_ok",
        })
    }
}

pub struct EchRelayOutcome {
    pub inner_sni: Option<String>,
    pub target: String,
    pub rule: String,
    pub status: &'static str,
}

#[derive(Clone)]
struct StoreDynamicCertIssuer {
    certs: LeafCertStore,
}

impl DynamicCertIssuer for StoreDynamicCertIssuer {
    async fn issue_cert(
        &self,
        context: CertificateIssuanceContext,
    ) -> Result<ServerAuthData, BoxError> {
        let host = match context.server_identity.as_ref() {
            Some(CertificateIdentity::Dns(d)) => d.as_str().to_string(),
            Some(CertificateIdentity::Ip(ip)) => ip.to_string(),
            None => "localhost".to_string(),
        };
        let leaf = self.certs.get_or_issue(&host).map_err(BoxError::from)?;
        Ok(ServerAuthData::new(
            vec![CertificateDer::from(leaf.cert_der)],
            PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(leaf.key_der)),
        ))
    }
}

#[derive(Clone)]
struct CaptureTlsStreamService;

impl<S> Service<S> for CaptureTlsStreamService
where
    S: Send + 'static,
{
    type Output = S;
    type Error = BoxError;

    async fn serve(&self, stream: S) -> Result<Self::Output, Self::Error> {
        Ok(stream)
    }
}

async fn connect_tcp_happy_eyeballs_ech(
    addrs: &[SocketAddr],
    outbound_bind: Option<&str>,
    timeout: Duration,
) -> io::Result<TcpStream> {
    let mut last_err = io::Error::new(io::ErrorKind::NotFound, "No upstream addresses resolved");
    for addr in addrs {
        match crate::handlers::tcp_proxy::connect_tcp_with_options(
            *addr,
            outbound_bind,
            timeout,
            true,
            true,
        )
        .await
        {
            Ok(sock) => return Ok(sock),
            Err(err) => last_err = err,
        }
    }
    Err(last_err)
}

#[derive(Clone)]
pub(crate) struct RulesMiddlewareLayer {
    pub(crate) rules: Arc<ArcSwap<CompiledRulesEngine>>,
    pub(crate) roto: RotoEngine,
    pub(crate) mirror_suffix: Arc<ArcSwap<Option<String>>>,
    pub(crate) browser_profile: Arc<ArcSwap<BrowserProfile>>,
}

impl RulesMiddlewareLayer {
    pub(crate) fn new(rules: Arc<ArcSwap<CompiledRulesEngine>>, roto: RotoEngine) -> Self {
        Self {
            rules,
            roto,
            mirror_suffix: Arc::new(ArcSwap::from_pointee(None)),
            browser_profile: Arc::new(ArcSwap::from_pointee(BrowserProfile::Default)),
        }
    }

    pub(crate) fn with_mirror_suffix(
        mut self,
        mirror_suffix: Arc<ArcSwap<Option<String>>>,
    ) -> Self {
        self.mirror_suffix = mirror_suffix;
        self
    }

    pub(crate) fn with_browser_profile(
        mut self,
        browser_profile: Arc<ArcSwap<BrowserProfile>>,
    ) -> Self {
        self.browser_profile = browser_profile;
        self
    }
}

pub(crate) fn browser_profile_user_agent(profile: BrowserProfile) -> Option<&'static str> {
    match profile {
        BrowserProfile::Default => None,
        BrowserProfile::Chrome => Some(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36",
        ),
        BrowserProfile::Firefox => Some(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:138.0) Gecko/20100101 Firefox/138.0",
        ),
        BrowserProfile::Safari => Some(
            "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.4 Safari/605.1.15",
        ),
    }
}

impl<S> Layer<S> for RulesMiddlewareLayer {
    type Service = RulesMiddlewareService<S>;

    fn layer(&self, inner: S) -> Self::Service {
        RulesMiddlewareService {
            inner,
            rules: Arc::clone(&self.rules),
            roto: self.roto.clone(),
            mirror_suffix: Arc::clone(&self.mirror_suffix),
            browser_profile: Arc::clone(&self.browser_profile),
        }
    }
}

#[derive(Clone)]
pub(crate) struct RulesMiddlewareService<S> {
    inner: S,
    rules: Arc<ArcSwap<CompiledRulesEngine>>,
    roto: RotoEngine,
    mirror_suffix: Arc<ArcSwap<Option<String>>>,
    browser_profile: Arc<ArcSwap<BrowserProfile>>,
}

impl<S, E> Service<Request> for RulesMiddlewareService<S>
where
    S: Service<Request, Output = Response, Error = E> + Clone + Send + Sync + 'static,
    E: Into<BoxError> + Send + 'static,
{
    type Output = Response;
    type Error = BoxError;

    async fn serve(&self, mut req: Request) -> Result<Self::Output, Self::Error> {
        let engine = self.rules.load_full();
        let raw_host = extract_request_host(&req);
        let mirror_target = self
            .mirror_suffix
            .load()
            .as_deref()
            .and_then(|suf| parse_mirror_host(&raw_host, suf))
            .filter(|m| !m.needs_redirect);
        if let Some(ref mirror) = mirror_target
            && let Ok(hv) = HeaderValue::from_str(&mirror.target_host)
        {
            req.headers_mut().insert(HOST, hv);
        }

        if let Some(ua) = browser_profile_user_agent(**self.browser_profile.load())
            && let Ok(hv) = HeaderValue::from_str(ua)
        {
            req.headers_mut().insert(USER_AGENT, hv);
        }

        let host = mirror_target
            .as_ref()
            .map(|m| m.target_host.clone())
            .unwrap_or(raw_host);
        let path_only = uri_path_str(req.uri());
        let path = uri_path_and_query(req.uri());

        // 1. Virtual JS asset hosting: https://<slug>.internal-proxy/... or /__mendako/js/<slug>.js
        if let Some(asset) = engine.resolve_js_asset(&host, &path_only) {
            let ct = asset
                .content_type
                .as_deref()
                .filter(|s| !s.trim().is_empty())
                .unwrap_or("application/javascript; charset=utf-8");
            let cc = asset
                .cache_control
                .as_deref()
                .filter(|s| !s.trim().is_empty())
                .unwrap_or("public, max-age=86400, stale-while-revalidate=604800");
            let etag = compute_js_asset_etag(asset.content.as_bytes());
            let if_none_match = req
                .headers()
                .get(rama::http::header::IF_NONE_MATCH)
                .and_then(|v| v.to_str().ok());
            if let Some(inm) = if_none_match
                && etag_matches(inm, &etag)
            {
                return Ok(Response::builder()
                    .status(StatusCode::NOT_MODIFIED)
                    .header(rama::http::header::ETAG, etag)
                    .header(CACHE_CONTROL, cc)
                    .body(Body::empty())
                    .map_err(BoxError::from)?);
            }
            return Ok(Response::builder()
                .status(StatusCode::OK)
                .header(CONTENT_TYPE, ct)
                .header(CACHE_CONTROL, cc)
                .header(rama::http::header::ETAG, etag)
                .header("x-content-type-options", "nosniff")
                .body(Body::from(asset.content.clone()))
                .map_err(BoxError::from)?);
        }

        // 1b. Cross-origin GM_xmlhttpRequest proxy endpoint (SSRF-protected)
        if path_only == "/__mendako/gm-xhr" {
            return handle_gm_xhr_proxy(req).await;
        }

        // 1.5. Evaluate hot-reloaded Roto JIT scripts before static rules.
        match self.roto.eval_request(&host, &path) {
            RotoDecision::Allow => {}
            RotoDecision::Block { script } => {
                return Ok(Response::builder()
                    .status(StatusCode::FORBIDDEN)
                    .header(CONTENT_TYPE, "text/plain; charset=utf-8")
                    .body(Body::from(format!("Blocked by Roto script '{script}'")))
                    .map_err(BoxError::from)?);
            }
            RotoDecision::Redirect { location, .. } => {
                return Ok(Response::builder()
                    .status(StatusCode::FOUND)
                    .header(LOCATION, location)
                    .body(Body::empty())
                    .map_err(BoxError::from)?);
            }
            RotoDecision::RewritePath { path: new_path, .. } => {
                if let Ok(new_uri) = new_path.parse::<Uri>() {
                    *req.uri_mut() = new_uri;
                }
            }
        }

        let matched: Vec<Arc<CompiledProxyRule>> = engine.match_rules(&host, &path);
        if matched.is_empty() && mirror_target.is_none() {
            return self.inner.serve(req).await.map_err(Into::into);
        }

        // 2. Pre-upstream actions: block, redirect, request header mutations, path rewrite
        let mut need_strip_csp = false;
        let mut inject_slugs: Vec<String> = Vec::new();
        let mut inject_pos = InjectPosition::HeadStart;
        let mut body_replacements: Vec<(String, String)> = Vec::new();

        for rule in &matched {
            let cfg = &rule.cfg;
            match cfg.action {
                ProxyRuleAction::Block => {
                    let status = StatusCode::from_u16(cfg.block_status.unwrap_or(403))
                        .unwrap_or(StatusCode::FORBIDDEN);
                    let body = cfg.block_body.clone().unwrap_or_default();
                    return Ok(Response::builder()
                        .status(status)
                        .header(CONTENT_TYPE, "text/plain; charset=utf-8")
                        .body(Body::from(body))
                        .map_err(BoxError::from)?);
                }
                ProxyRuleAction::Redirect => {
                    let status = StatusCode::from_u16(cfg.redirect_status.unwrap_or(302))
                        .unwrap_or(StatusCode::FOUND);
                    let loc = cfg.redirect_url.as_deref().unwrap_or("/");
                    return Ok(Response::builder()
                        .status(status)
                        .header(LOCATION, loc)
                        .body(Body::empty())
                        .map_err(BoxError::from)?);
                }
                ProxyRuleAction::Modify | ProxyRuleAction::InjectJs => {
                    if let (Some(from), Some(to)) = (
                        cfg.rewrite_path_from.as_deref().filter(|s| !s.is_empty()),
                        cfg.rewrite_path_to.as_deref(),
                    ) {
                        let current_pq = uri_path_and_query(req.uri());
                        if let Some(updated_pq) = current_pq.strip_prefix(from).map(|r| format!("{to}{r}"))
                            && let Ok(new_uri) = updated_pq.parse::<Uri>()
                        {
                            *req.uri_mut() = new_uri;
                        }
                    }

                    if let Some(remove_list) = &cfg.remove_request_headers {
                        for name in remove_list {
                            if let Ok(hn) = HeaderName::from_bytes(name.trim().as_bytes()) {
                                req.headers_mut().remove(hn);
                            }
                        }
                    }
                    if let Some(set_map) = &cfg.set_request_headers {
                        for (k, v) in set_map {
                            if let (Ok(hn), Ok(hv)) = (
                                HeaderName::from_bytes(k.trim().as_bytes()),
                                HeaderValue::from_str(v),
                            ) {
                                req.headers_mut().insert(hn, hv);
                            }
                        }
                    }

                    if cfg.strip_csp {
                        need_strip_csp = true;
                    }
                    if let Some(slugs) = &cfg.inject_js_slugs {
                        for s in slugs {
                            let clean = s.trim();
                            if !clean.is_empty() {
                                inject_slugs.push(clean.to_string());
                            }
                        }
                        if let Some(pos) = cfg.inject_position {
                            inject_pos = pos;
                        }
                    }
                    if cfg.replace_body_enabled
                        && let (Some(find), Some(with)) = (
                            cfg.replace_body_find.as_deref().filter(|s| !s.is_empty()),
                            cfg.replace_body_with.as_deref(),
                        )
                    {
                        body_replacements.push((find.to_string(), with.to_string()));
                    }
                }
            }
        }

        // 3. Forward request upstream
        let mut resp = self.inner.serve(req).await.map_err(Into::into)?;

        // 4. Response header mutations
        for rule in &matched {
            let cfg = &rule.cfg;
            if let Some(remove_list) = &cfg.remove_response_headers {
                for name in remove_list {
                    if let Ok(hn) = HeaderName::from_bytes(name.trim().as_bytes()) {
                        resp.headers_mut().remove(hn);
                    }
                }
            }
            if let Some(set_map) = &cfg.set_response_headers {
                for (k, v) in set_map {
                    if let (Ok(hn), Ok(hv)) = (
                        HeaderName::from_bytes(k.trim().as_bytes()),
                        HeaderValue::from_str(v),
                    ) {
                        resp.headers_mut().insert(hn, hv);
                    }
                }
            }
        }
        if need_strip_csp {
            resp.headers_mut().remove("content-security-policy");
            resp.headers_mut()
                .remove("content-security-policy-report-only");
        }

        if let Some(ref mirror) = mirror_target {
            if let Some(loc_str) = resp
                .headers()
                .get(LOCATION)
                .and_then(|v| v.to_str().ok())
                .map(|s| s.to_string())
                && let Some(rewritten) = rewrite_mirror_location(&loc_str, mirror)
                && let Ok(hv) = HeaderValue::from_str(&rewritten)
            {
                resp.headers_mut().insert(LOCATION, hv);
            }

            let cookies: Vec<HeaderValue> = resp
                .headers()
                .get_all(SET_COOKIE)
                .iter()
                .filter_map(|v| v.to_str().ok())
                .map(scope_set_cookie_to_mirror)
                .filter_map(|s| HeaderValue::from_str(&s).ok())
                .collect();
            if !cookies.is_empty() {
                resp.headers_mut().remove(SET_COOKIE);
                for c in cookies {
                    resp.headers_mut().append(SET_COOKIE, c);
                }
            }
        }

        // 5. Optional body mutation (zero-copy streaming whenever neither flag applies)
        let is_html = resp
            .headers()
            .get(CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .map(|ct| ct.to_ascii_lowercase().contains("text/html"))
            .unwrap_or(false);
        let is_json = resp
            .headers()
            .get(CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .map(|ct| ct.to_ascii_lowercase().contains("application/json"))
            .unwrap_or(false);
        let should_inject_html = is_html && !inject_slugs.is_empty();
        let should_replace_body = !body_replacements.is_empty();
        let should_rewrite_mirror_body = mirror_target.is_some() && (is_html || is_json);

        if resp.headers().contains_key("content-encoding")
            || resp.headers().contains_key("content-range")
            || (!should_inject_html && !should_replace_body && !should_rewrite_mirror_body)
        {
            return Ok(resp);
        }

        let (mut parts, body) = resp.into_parts();
        let mut bytes = match buffer_for_rewrite(body, 8 * 1024 * 1024).await? {
            Ok(bytes) => bytes,
            Err(original) => return Ok(Response::from_parts(parts, original)),
        };

        if should_rewrite_mirror_body && let Some(ref mirror) = mirror_target {
            bytes = rewrite_mirror_body_links(&bytes, mirror);
        }

        if should_replace_body
            && let Ok(mut text) = String::from_utf8(bytes.clone())
        {
            for (find, with) in &body_replacements {
                text = text.replace(find, with);
            }
            bytes = text.into_bytes();
        }
        if should_inject_html {
            let rules_snap = self.rules.load();
            bytes = inject_scripts_into_html_with_assets(
                &bytes,
                &inject_slugs,
                inject_pos,
                &rules_snap.js_assets,
            );
        }

        parts.headers.remove("etag");
        parts.headers.remove("content-md5");
        parts.headers.remove("content-digest");
        parts.headers.remove(CONTENT_LENGTH);
        if let Ok(len_val) = HeaderValue::from_str(&bytes.len().to_string()) {
            parts.headers.insert(CONTENT_LENGTH, len_val);
        }
        Ok(Response::from_parts(parts, Body::from(bytes)))
    }
}

// Preserve the prefix and stream the rest unchanged on overflow or trailers.
async fn buffer_for_rewrite(mut body: Body, limit: usize) -> Result<Result<Vec<u8>, Body>, BoxError> {
    use rama::http::body::Frame;
    let mut prefix = Vec::new();
    while let Some(frame) = body.frame().await {
        let frame = frame?;
        if let Some(data) = frame.data_ref()
            && data.len() <= limit - prefix.len()
        {
            prefix.extend_from_slice(data);
            continue;
        }
        let mut pending = std::collections::VecDeque::new();
        if !prefix.is_empty() {
            pending.push_back(Frame::data(bytes::Bytes::from(prefix)));
        }
        pending.push_back(frame);
        let stream = rama::futures::stream::unfold((pending, body), |(mut pending, mut body)| async move {
            let item = match pending.pop_front() {
                Some(frame) => Ok(frame),
                None => body.frame().await?,
            };
            Some((item, (pending, body)))
        });
        return Ok(Err(Body::from_frame_stream(stream)));
    }
    Ok(Ok(prefix))
}

fn uri_path_str(uri: &Uri) -> String {
    uri.path()
        .map(|p| p.as_encoded_str().into_owned())
        .unwrap_or_else(|| "/".to_string())
}

fn uri_path_and_query(uri: &Uri) -> String {
    let p = uri_path_str(uri);
    match uri.query() {
        Some(q) => format!("{p}?{}", q.as_encoded_str()),
        None => p,
    }
}

fn compute_js_asset_etag(bytes: &[u8]) -> String {
    use sha2::{Digest, Sha256};
    let digest = Sha256::digest(bytes);
    let mut hex = String::with_capacity(18);
    hex.push('"');
    for b in &digest[..8] {
        use std::fmt::Write;
        let _ = write!(hex, "{b:02x}");
    }
    hex.push('"');
    hex
}

fn etag_matches(if_none_match: &str, etag: &str) -> bool {
    let target = etag.trim().strip_prefix("W/").unwrap_or(etag.trim());
    for candidate in if_none_match.split(',') {
        let c = candidate.trim();
        if c == "*" {
            return true;
        }
        let normalized = c.strip_prefix("W/").unwrap_or(c);
        if normalized == target {
            return true;
        }
    }
    false
}

#[derive(serde::Deserialize)]
struct GmXhrProxyRequest {
    url: String,
    #[serde(default = "default_gm_method")]
    method: String,
    #[serde(default)]
    headers: std::collections::HashMap<String, String>,
    #[serde(default)]
    data: Option<String>,
    #[serde(default)]
    timeout_ms: Option<u64>,
}

fn default_gm_method() -> String {
    "GET".to_string()
}

#[derive(serde::Serialize)]
struct GmXhrProxyResponse {
    status: u16,
    status_text: String,
    final_url: String,
    headers: std::collections::HashMap<String, String>,
    body: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    error: Option<String>,
}

fn json_gm_xhr_error(status: StatusCode, msg: impl Into<String>) -> Result<Response, BoxError> {
    let payload = GmXhrProxyResponse {
        status: status.as_u16(),
        status_text: status.canonical_reason().unwrap_or("Error").to_string(),
        final_url: String::new(),
        headers: std::collections::HashMap::new(),
        body: String::new(),
        error: Some(msg.into()),
    };
    let json = serde_json::to_vec(&payload).map_err(BoxError::from)?;
    Response::builder()
        .status(status)
        .header(CONTENT_TYPE, "application/json; charset=utf-8")
        .header(CACHE_CONTROL, "no-store")
        .body(Body::from(json))
        .map_err(BoxError::from)
}

fn parse_gm_target_url(raw: &str) -> Result<(bool, String, u16, String), String> {
    let trimmed = raw.trim();
    let (is_tls, rest, default_port) = if let Some(r) = trimmed.strip_prefix("https://") {
        (true, r, 443u16)
    } else if let Some(r) = trimmed.strip_prefix("http://") {
        (false, r, 80u16)
    } else {
        return Err("Only http:// and https:// URLs are allowed.".to_string());
    };

    let (authority, path_and_query) = match rest.find('/') {
        Some(idx) => (&rest[..idx], &rest[idx..]),
        None => (rest, "/"),
    };
    if authority.is_empty() || authority.contains('@') {
        return Err("Invalid target authority.".to_string());
    }

    let (host, port) = if let Some(bracketed) = authority.strip_prefix('[') {
        let end = bracketed.find(']').ok_or_else(|| "Invalid IPv6 host.".to_string())?;
        let h = bracketed[..end].to_string();
        let after = &bracketed[end + 1..];
        let p = if let Some(port_str) = after.strip_prefix(':') {
            port_str.parse::<u16>().map_err(|_| "Invalid target port.".to_string())?
        } else {
            default_port
        };
        (h, p)
    } else if let Some((h, port_str)) = authority.rsplit_once(':') {
        let p = port_str.parse::<u16>().map_err(|_| "Invalid target port.".to_string())?;
        (h.to_string(), p)
    } else {
        (authority.to_string(), default_port)
    };

    if host.trim().is_empty() {
        return Err("Target host is empty.".to_string());
    }

    Ok((is_tls, host, port, path_and_query.to_string()))
}

async fn handle_gm_xhr_proxy(req: Request) -> Result<Response, BoxError> {
    if req.method() != rama::http::Method::POST {
        return json_gm_xhr_error(StatusCode::METHOD_NOT_ALLOWED, "Only POST is supported.");
    }

    let limited = rama::http::body::util::Limited::new(req.into_body(), 2 * 1024 * 1024);
    let collected = match limited.collect().await {
        Ok(c) => c,
        Err(_) => {
            return json_gm_xhr_error(StatusCode::PAYLOAD_TOO_LARGE, "Request payload exceeds 2 MiB.");
        }
    };
    let payload: GmXhrProxyRequest = match serde_json::from_slice(&collected.to_bytes()) {
        Ok(p) => p,
        Err(e) => {
            return json_gm_xhr_error(StatusCode::BAD_REQUEST, format!("Invalid JSON: {e}"));
        }
    };

    let (is_tls, host, port, path_and_query) = match parse_gm_target_url(&payload.url) {
        Ok(v) => v,
        Err(msg) => return json_gm_xhr_error(StatusCode::BAD_REQUEST, msg),
    };

    let method = payload.method.trim().to_ascii_uppercase();
    if !matches!(method.as_str(), "GET" | "POST" | "PUT" | "PATCH" | "DELETE" | "HEAD" | "OPTIONS") {
        return json_gm_xhr_error(StatusCode::BAD_REQUEST, "Unsupported HTTP method.");
    }

    // SSRF protection: resolve host and require strictly public routable IP.
    let resolved = match tokio::net::lookup_host((host.as_str(), port)).await {
        Ok(iter) => iter.collect::<Vec<_>>(),
        Err(e) => {
            return json_gm_xhr_error(StatusCode::BAD_GATEWAY, format!("DNS resolution failed: {e}"));
        }
    };
    let target_addr = match resolved.into_iter().find(|a| crate::resolver::is_public_routable_ip(a.ip())) {
        Some(a) => a,
        None => {
            return json_gm_xhr_error(StatusCode::FORBIDDEN, "Blocked non-public target address (SSRF guard).");
        }
    };

    let timeout = Duration::from_millis(payload.timeout_ms.unwrap_or(15_000).clamp(1_000, 30_000));
    let mut raw_req = format!(
        "{method} {path_and_query} HTTP/1.1\r\nHost: {host}{}\r\nConnection: close\r\n",
        if (is_tls && port == 443) || (!is_tls && port == 80) {
            String::new()
        } else {
            format!(":{port}")
        }
    );
    for (k, v) in &payload.headers {
        let kl = k.trim().to_ascii_lowercase();
        if matches!(kl.as_str(), "host" | "connection" | "content-length" | "transfer-encoding") {
            continue;
        }
        if k.contains('\r') || k.contains('\n') || v.contains('\r') || v.contains('\n') {
            continue;
        }
        raw_req.push_str(&format!("{}: {}\r\n", k.trim(), v.trim()));
    }
    let body_bytes = payload.data.as_deref().unwrap_or("").as_bytes();
    if !body_bytes.is_empty() {
        raw_req.push_str(&format!("Content-Length: {}\r\n", body_bytes.len()));
    }
    raw_req.push_str("\r\n");

    let exec = tokio::time::timeout(timeout, async {
        use tokio::io::AsyncReadExt;
        let tcp = TcpStream::connect(target_addr).await.map_err(|e| format!("Connect failed: {e}"))?;
        let mut resp_bytes = Vec::new();

        if is_tls {
            let connector = SslConnector::builder(SslMethod::tls())
                .map_err(|e| format!("TLS builder failed: {e}"))?
                .build();
            let cfg = connector.configure().map_err(|e| format!("TLS configure failed: {e}"))?;
            let mut tls_stream = boring_connect(cfg, Some(&host), tcp)
                .await
                .map_err(|e| format!("TLS handshake failed: {e}"))?;
            tls_stream.write_all(raw_req.as_bytes()).await.map_err(|e| format!("Write failed: {e}"))?;
            if !body_bytes.is_empty() {
                tls_stream.write_all(body_bytes).await.map_err(|e| format!("Body write failed: {e}"))?;
            }
            tls_stream.flush().await.map_err(|e| format!("Flush failed: {e}"))?;
            (&mut tls_stream)
                .take(4 * 1024 * 1024)
                .read_to_end(&mut resp_bytes)
                .await
                .map_err(|e| format!("Read failed: {e}"))?;
        } else {
            let mut stream = tcp;
            stream.write_all(raw_req.as_bytes()).await.map_err(|e| format!("Write failed: {e}"))?;
            if !body_bytes.is_empty() {
                stream.write_all(body_bytes).await.map_err(|e| format!("Body write failed: {e}"))?;
            }
            stream.flush().await.map_err(|e| format!("Flush failed: {e}"))?;
            (&mut stream)
                .take(4 * 1024 * 1024)
                .read_to_end(&mut resp_bytes)
                .await
                .map_err(|e| format!("Read failed: {e}"))?;
        }

        Ok::<Vec<u8>, String>(resp_bytes)
    })
    .await;

    let resp_bytes = match exec {
        Ok(Ok(b)) => b,
        Ok(Err(err)) => return json_gm_xhr_error(StatusCode::BAD_GATEWAY, err),
        Err(_) => return json_gm_xhr_error(StatusCode::GATEWAY_TIMEOUT, "Upstream request timed out."),
    };

    let (head_bytes, body_slice) = match resp_bytes.windows(4).position(|w| w == b"\r\n\r\n") {
        Some(idx) => (&resp_bytes[..idx], &resp_bytes[idx + 4..]),
        None => return json_gm_xhr_error(StatusCode::BAD_GATEWAY, "Malformed HTTP response."),
    };

    let head_str = String::from_utf8_lossy(head_bytes);
    let mut lines = head_str.lines();
    let status_line = lines.next().unwrap_or("HTTP/1.1 502 Bad Gateway");
    let mut parts = status_line.splitn(3, ' ');
    let _ = parts.next();
    let status_code = parts.next().and_then(|s| s.parse::<u16>().ok()).unwrap_or(502);
    let status_text = parts.next().unwrap_or("").to_string();

    let mut headers = std::collections::HashMap::new();
    for line in lines {
        if let Some((k, v)) = line.split_once(':') {
            headers.insert(k.trim().to_ascii_lowercase(), v.trim().to_string());
        }
    }

    let reply = GmXhrProxyResponse {
        status: status_code,
        status_text,
        final_url: payload.url,
        headers,
        body: String::from_utf8_lossy(body_slice).into_owned(),
        error: None,
    };
    let json = serde_json::to_vec(&reply).map_err(BoxError::from)?;
    Response::builder()
        .status(StatusCode::OK)
        .header(CONTENT_TYPE, "application/json; charset=utf-8")
        .header(CACHE_CONTROL, "no-store")
        .body(Body::from(json))
        .map_err(BoxError::from)
}

fn extract_request_host(req: &Request) -> String {
    if let Some(h) = req
        .headers()
        .get(HOST)
        .and_then(|v| v.to_str().ok())
        .map(str::trim)
        .filter(|s| !s.is_empty())
    {
        return h
            .split(':')
            .next()
            .unwrap_or(h)
            .trim()
            .to_ascii_lowercase();
    }
    req.uri()
        .host()
        .map(|h| h.to_string().to_ascii_lowercase())
        .unwrap_or_default()
}

fn build_active_mitm(
    policy: TlsPolicy,
    cert_pem: &str,
    key_pem: &str,
    cache_capacity: usize,
    leaf_ttl_days: u32,
    rules: Arc<ArcSwap<CompiledRulesEngine>>,
    roto: RotoEngine,
    mirror_suffix: Arc<ArcSwap<Option<String>>>,
    browser_profile: Arc<ArcSwap<BrowserProfile>>,
) -> Result<ActiveMitm, String> {
    let ca_cert = X509::from_pem(cert_pem.as_bytes())
        .map_err(|e| format!("Failed parsing MITM CA certificate PEM for BoringSSL: {e}"))?;
    let ca_key = PKey::private_key_from_pem(key_pem.as_bytes())
        .map_err(|e| format!("Failed parsing MITM CA private key PEM for BoringSSL: {e}"))?;

    let public_key = ca_cert.public_key().map_err(|e| format!("Invalid CA public key: {e}"))?;
    if !public_key.public_eq(&ca_key) {
        return Err("MITM CA certificate and private key do not match".into());
    }
    let scope = Scope::new().with_grace(Duration::from_secs(15));
    let weak_scope = scope.clone_weak();

    let http_mitm_relay = HttpMitmRelay::new(weak_scope.clone()).with_http_middleware((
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

    let maybe_http_relay = HttpPeekRouter::new(http_mitm_relay)
        .with_fallback(MapOutputLayer::new(drop).into_layer(IoForwardService::new(weak_scope)));

    let issuer = InMemoryBoringMitmCertIssuer::new(ca_cert, ca_key);
    let cache_cfg = BoringMitmCertIssuerCacheConfig {
        max_size: NonZeroU64::new(cache_capacity as u64).unwrap_or(NonZeroU64::MIN),
        ttl: Some(Duration::from_secs(u64::from(leaf_ttl_days) * 86_400)),
    };
    let tls_mitm_relay = TlsMitmRelay::new_with_cached_issuer_and_config(issuer, cache_cfg);

    let relay = Arc::new(tls_mitm_relay);
    let next = maybe_http_relay.clone();
    type Peeked = rama::io::peek::PeekMapped<MitmBridge,
        rama::tls::server::TlsClientHelloPrefixedIo<ServiceInput<PrefixedTcpStream>>>;
    let tls = rama::service::service_fn(move |request: rama::tls::server::InputWithClientHello<Peeked>| {
        let relay = relay.clone();
        let next = next.clone();
        async move {
            let input = request.input;
            let hello = request.client_hello;
            let ech = input.extensions().contains::<rama::net::tls::TargetEchConfig>();
            let cfg = policy.tcp(&hello, ech)?;
            use rama::tls::boring::{
                client::{BoringClientConfigExt, TlsConnectorData},
                core::ssl::UnknownValues,
            };
            // Overlay the policy on the client's fingerprint. Unsupported
            // fingerprint fields may be dropped before opening the TLS session.
            let mirrored = rama::tls::client::TlsClientConfig::new_from_client_hello(&hello)
                .with_unknown_values(UnknownValues::Drop)
                .with_overrides(cfg.as_extensions());
            let data = TlsConnectorData::try_from(&mirrored)
                .or_else(|_| TlsConnectorData::try_from(&cfg))?;
            input.ingress.extensions().insert(rama::tls::SecureTransport::with_client_hello(hello));
            let streams = relay.handshake(input, Some(data)).await.map_err(BoxError::from)?;
            next.serve(streams).await.map(drop).map_err(Into::<BoxError>::into)
        }
    });
    let app_mitm_relay = PeekTlsClientHelloService::new(tls).with_fallback(maybe_http_relay);

    let service = app_mitm_relay.boxed();

    Ok(ActiveMitm {
        policy,
        _scope: scope,
        service,
        ca_cert_pem: cert_pem.to_string(),
        ca_key_pem: key_pem.to_string(),
        cache_capacity,
        leaf_ttl_days,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;
    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    use tokio::net::TcpListener;
    use rama::tls::boring::core::ssl::{SslAcceptor, SslConnector, SslMethod, SslVerifyMode};
    use rama::tls::boring::core::tokio::{accept as boring_accept, connect as boring_connect};
    use rcgen::{BasicConstraints, CertificateParams, DistinguishedName, DnType, IsCa, KeyPair, KeyUsagePurpose, PKCS_ECDSA_P256_SHA256};

    include!("mitm_http2_tests.rs");

    fn make_ca_pem() -> (String, String) {
        let mut params = CertificateParams::default();
        params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
        let mut dn = DistinguishedName::new();
        dn.push(DnType::CommonName, "Mendako E2E Test CA");
        params.distinguished_name = dn;
        params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign];
        let key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
        let cert = params.self_signed(&key).unwrap();
        (cert.pem(), key.serialize_pem())
    }

    fn make_origin_pem(host: &str) -> (String, String) {
        let params = CertificateParams::new(vec![host.to_string()]).unwrap();
        let key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
        let cert = params.self_signed(&key).unwrap();
        (cert.pem(), key.serialize_pem())
    }

    #[tokio::test]
    async fn prefixed_tcp_stream_replays_prefix_before_socket_reads() {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();

        let server = tokio::spawn(async move {
            let (mut sock, _) = listener.accept().await.unwrap();
            sock.write_all(b"world").await.unwrap();
            let mut got = [0u8; 4];
            sock.read_exact(&mut got).await.unwrap();
            got
        });

        let client = TcpStream::connect(addr).await.unwrap();
        let mut prefixed = PrefixedTcpStream::new(b"hello ".to_vec(), client);

        let mut out = [0u8; 11];
        prefixed.read_exact(&mut out).await.unwrap();
        assert_eq!(&out, b"hello world");

        prefixed.write_all(b"ping").await.unwrap();
        assert_eq!(&server.await.unwrap(), b"ping");
    }

    #[tokio::test]
    async fn oversized_rewrite_preserves_prefix_and_remaining_frames() {
        let chunks = [b"abc", b"def", b"ghi"];
        let stream = rama::futures::stream::iter(chunks.map(|chunk| {
            Ok::<_, BoxError>(bytes::Bytes::copy_from_slice(chunk))
        }));
        let original = buffer_for_rewrite(Body::from_stream(stream), 4).await.unwrap().unwrap_err();
        assert_eq!(original.collect().await.unwrap().to_bytes().as_ref(), b"abcdefghi");
    }

    #[test]
    fn rejects_mismatched_mitm_ca_key() {
        let (cert, _) = make_ca_pem();
        let (_, key) = make_ca_pem();
        let result = MitmRuntime::new().configure(&MitmConfig {
            enabled: true,
            ca_cert_pem: Some(cert),
            ca_key_pem: Some(key),
            ..Default::default()
        });
        assert!(result.is_err());
    }

    #[tokio::test]
    async fn mitm_relay_replays_client_hello_signs_leaf_and_applies_rules() {
        use crate::rules::{ProxyJsAssetConfig, ProxyRuleConfig};

        let (ca_cert_pem, ca_key_pem) = make_ca_pem();
        let (orig_cert_pem, orig_key_pem) = make_origin_pem("example.test");

        // 1. Start local TLS origin server serving simple HTML + CSP header
        let origin_listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let origin_addr = origin_listener.local_addr().unwrap();
        let mut acceptor_builder = SslAcceptor::mozilla_intermediate(SslMethod::tls()).unwrap();
        acceptor_builder
            .set_certificate(&X509::from_pem(orig_cert_pem.as_bytes()).unwrap())
            .unwrap();
        acceptor_builder
            .set_private_key(&PKey::private_key_from_pem(orig_key_pem.as_bytes()).unwrap())
            .unwrap();
        let origin_acceptor = acceptor_builder.build();

        let origin_task = tokio::spawn(async move {
            let (tcp, _) = origin_listener.accept().await.unwrap();
            let mut tls = boring_accept(&origin_acceptor, tcp).await.unwrap();
            let mut req_buf = [0u8; 2048];
            let _ = tls.read(&mut req_buf).await.unwrap();
            let body = "<html><head><title>t</title></head><body>ok</body></html>";
            let resp = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Security-Policy: default-src 'none'\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                body.len(),
                body
            );
            tls.write_all(resp.as_bytes()).await.unwrap();
            let _ = tls.shutdown().await;
        });

        // 2. Configure MitmRuntime with CA, header rule, strip_csp, and inject_js
        let runtime = Arc::new(MitmRuntime::new());
        let mut set_resp = HashMap::new();
        set_resp.insert("x-mendako-mitm".to_string(), "1".to_string());
        runtime.update_rules(CompiledRulesEngine::compile(
            &[ProxyRuleConfig {
                id: "r1".into(),
                name: "test-inject".into(),
                enabled: true,
                priority: 1,
                host_pattern: r"example\.test$".into(),
                set_response_headers: Some(set_resp),
                strip_csp: true,
                inject_js_slugs: Some(vec!["probe".into()]),
                ..Default::default()
            }],
            &[ProxyJsAssetConfig {
                id: "j1".into(),
                slug: "probe".into(),
                name: "Probe".into(),
                enabled: true,
                content: "console.log('ok');".into(),
                ..Default::default()
            }],
        ));
        runtime
            .configure(&MitmConfig {
                enabled: true,
                ca_cert_pem: Some(ca_cert_pem),
                ca_key_pem: Some(ca_key_pem),
                leaf_ttl_days: 7,
                leaf_cache_capacity: 64,
                ..MitmConfig::default()
            })
            .unwrap();

        // 3. Start proxy listener that READS part of ClientHello (just like tcp_proxy.rs!)
        //    and replays it into MitmRuntime::relay_tcp.
        let proxy_listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let proxy_addr = proxy_listener.local_addr().unwrap();
        let rt_clone = Arc::clone(&runtime);
        let proxy_task = tokio::spawn(async move {
            let (mut client, _) = proxy_listener.accept().await.unwrap();
            let mut consumed = vec![0u8; 64];
            let n = client.read(&mut consumed).await.unwrap();
            consumed.truncate(n);
            let upstream = TcpStream::connect(origin_addr).await.unwrap();
            rt_clone.relay_tcp(client, consumed, upstream, &orig_cert_pem).await.unwrap();
        });

        // 4. Connect with BoringSSL TLS client and send HTTP/1.1 GET
        let mut conn_builder = SslConnector::builder(SslMethod::tls()).unwrap();
        conn_builder.set_verify(SslVerifyMode::NONE);
        let connector = conn_builder.build();
        let client_cfg = connector
            .configure()
            .unwrap()
            .verify_hostname(false);

        let tcp = TcpStream::connect(proxy_addr).await.unwrap();
        let mut tls = tokio::time::timeout(
            Duration::from_secs(10),
            boring_connect(client_cfg, Some("example.test"), tcp),
        )
        .await
        .expect("MITM TLS handshake timed out")
        .expect("MITM TLS handshake failed");

        let issuer_text = format!("{:?}", tls.ssl().peer_certificate().unwrap().issuer_name());
        assert!(
            issuer_text.contains("Mendako E2E Test CA"),
            "Expected leaf cert issued by test CA, got: {issuer_text}"
        );

        tls.write_all(b"GET / HTTP/1.1\r\nHost: example.test\r\nConnection: close\r\n\r\n")
            .await
            .unwrap();
        let mut response = String::new();
        let _ = tls.read_to_string(&mut response).await;

        assert!(response.contains("200 OK"), "Unexpected response: {response}");
        assert!(
            response.to_ascii_lowercase().contains("x-mendako-mitm: 1"),
            "Missing injected header: {response}"
        );
        assert!(
            !response.to_ascii_lowercase().contains("content-security-policy:"),
            "CSP header should have been stripped: {response}"
        );
        assert!(
            response.contains("/__mendako/js/probe.js"),
            "Missing injected JS tag: {response}"
        );

        origin_task.await.unwrap();
        proxy_task.await.unwrap();
    }

    fn make_ca_pem_p384() -> (String, String) {
        let mut params = CertificateParams::default();
        params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
        let mut dn = DistinguishedName::new();
        dn.push(DnType::CommonName, "Mendako E2E P384 CA");
        params.distinguished_name = dn;
        params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign];
        let key = KeyPair::generate_for(&rcgen::PKCS_ECDSA_P384_SHA384).unwrap();
        let cert = params.self_signed(&key).unwrap();
        (cert.pem(), key.serialize_pem())
    }

    fn make_ca_pem_rsa2048() -> (String, String) {
        use rama::tls::boring::core::asn1::Asn1Time;
        use rama::tls::boring::core::bn::{BigNum, MsbOption};
        use rama::tls::boring::core::hash::MessageDigest;
        use rama::tls::boring::core::rsa::Rsa;
        use rama::tls::boring::core::x509::extension::{BasicConstraints as BoringBc, KeyUsage};
        use rama::tls::boring::core::x509::{X509Builder, X509NameBuilder};

        let rsa = Rsa::generate(2048).unwrap();
        let pkey = PKey::from_rsa(rsa).unwrap();
        let mut name = X509NameBuilder::new().unwrap();
        name.append_entry_by_text("CN", "Mendako E2E RSA2048 CA").unwrap();
        let name = name.build();

        let mut builder = X509Builder::new().unwrap();
        builder.set_version(2).unwrap();
        let mut serial = BigNum::new().unwrap();
        serial.rand(128, MsbOption::MAYBE_ZERO, false).unwrap();
        builder.set_serial_number(&serial.to_asn1_integer().unwrap()).unwrap();
        builder.set_subject_name(&name).unwrap();
        builder.set_issuer_name(&name).unwrap();
        builder.set_pubkey(&pkey).unwrap();
        builder.set_not_before(&Asn1Time::days_from_now(0).unwrap()).unwrap();
        builder.set_not_after(&Asn1Time::days_from_now(30).unwrap()).unwrap();
        let bc = BoringBc::new().critical().ca().build().unwrap();
        builder.append_extension(&bc).unwrap();
        let ku = KeyUsage::new().critical().key_cert_sign().crl_sign().build().unwrap();
        builder.append_extension(&ku).unwrap();
        builder.sign(&pkey, MessageDigest::sha256()).unwrap();

        let cert = builder.build();
        (
            String::from_utf8(cert.to_pem().unwrap()).unwrap(),
            String::from_utf8(pkey.private_key_to_pem_pkcs8().unwrap()).unwrap(),
        )
    }

    async fn run_tls_mitm_http1(
        ca_cert_pem: String,
        ca_key_pem: String,
        expected_issuer: &str,
        max_tls: Option<rama::tls::boring::core::ssl::SslVersion>,
        alpn_wire: Option<&[u8]>,
        rules: CompiledRulesEngine,
        roto_scripts: Vec<crate::rules::RotoScriptConfig>,
        host: &str,
        req_path: &str,
    ) -> (Option<String>, String) {
        let (orig_cert_pem, orig_key_pem) = make_origin_pem(host);
        let origin_listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let origin_addr = origin_listener.local_addr().unwrap();
        let mut acceptor_builder = SslAcceptor::mozilla_intermediate(SslMethod::tls()).unwrap();
        acceptor_builder
            .set_certificate(&X509::from_pem(orig_cert_pem.as_bytes()).unwrap())
            .unwrap();
        acceptor_builder
            .set_private_key(&PKey::private_key_from_pem(orig_key_pem.as_bytes()).unwrap())
            .unwrap();
        if let Some(proto) = max_tls {
            acceptor_builder.set_max_proto_version(Some(proto)).unwrap();
        }
        if alpn_wire.is_some() {
            acceptor_builder.set_alpn_select_callback(|_, client_protos| {
                rama::tls::boring::core::ssl::select_next_proto(b"\x08http/1.1", client_protos)
                    .ok_or(rama::tls::boring::core::ssl::AlpnError::NOACK)
            });
        }
        let origin_acceptor = acceptor_builder.build();

        let origin_task = tokio::spawn(async move {
            let Ok(Ok((tcp, _))) =
                tokio::time::timeout(Duration::from_secs(5), origin_listener.accept()).await
            else {
                return;
            };
            let Ok(mut tls) = boring_accept(&origin_acceptor, tcp).await else {
                return;
            };
            let mut req_buf = [0u8; 2048];
            let _ = tls.read(&mut req_buf).await;
            let body = "<html><head></head><body>origin-ok</body></html>";
            let resp = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                body.len(),
                body
            );
            let _ = tls.write_all(resp.as_bytes()).await;
            let _ = tls.shutdown().await;
        });

        let runtime = Arc::new(MitmRuntime::new());
        runtime.update_rules(rules);
        runtime.roto_engine().reload(&roto_scripts);
        runtime
            .configure(&MitmConfig {
                enabled: true,
                ca_cert_pem: Some(ca_cert_pem),
                ca_key_pem: Some(ca_key_pem),
                leaf_ttl_days: 7,
                leaf_cache_capacity: 64,
                ..MitmConfig::default()
            })
            .unwrap();

        let proxy_listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let proxy_addr = proxy_listener.local_addr().unwrap();
        let rt_clone = Arc::clone(&runtime);
        let proxy_task = tokio::spawn(async move {
            let (mut client, _) = proxy_listener.accept().await.unwrap();
            let mut consumed = vec![0u8; 128];
            let n = client.read(&mut consumed).await.unwrap();
            consumed.truncate(n);
            let upstream = TcpStream::connect(origin_addr).await.unwrap();
            let _ = rt_clone.relay_tcp(client, consumed, upstream, &orig_cert_pem).await;
        });

        let mut conn_builder = SslConnector::builder(SslMethod::tls()).unwrap();
        conn_builder.set_verify(SslVerifyMode::NONE);
        if let Some(proto) = max_tls {
            conn_builder.set_max_proto_version(Some(proto)).unwrap();
        }
        if let Some(alpn) = alpn_wire {
            conn_builder.set_alpn_protos(alpn).unwrap();
        }
        let connector = conn_builder.build();
        let client_cfg = connector.configure().unwrap().verify_hostname(false);

        let tcp = TcpStream::connect(proxy_addr).await.unwrap();
        let mut tls = tokio::time::timeout(
            Duration::from_secs(10),
            boring_connect(client_cfg, Some(host), tcp),
        )
        .await
        .expect("MITM TLS handshake timed out")
        .expect("MITM TLS handshake failed");

        let issuer_text = format!("{:?}", tls.ssl().peer_certificate().unwrap().issuer_name());
        assert!(
            issuer_text.contains(expected_issuer),
            "Expected issuer containing '{expected_issuer}', got: {issuer_text}"
        );
        let negotiated_alpn = tls
            .ssl()
            .selected_alpn_protocol()
            .map(|b| String::from_utf8_lossy(b).into_owned());

        let req = format!("GET {req_path} HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n");
        tls.write_all(req.as_bytes()).await.unwrap();
        let mut response = String::new();
        let _ = tls.read_to_string(&mut response).await;

        let _ = proxy_task.await;
        let _ = origin_task.await;
        (negotiated_alpn, response)
    }

    #[tokio::test]
    async fn mitm_relay_works_with_ecdsa_p384_ca_and_tls12() {
        use rama::tls::boring::core::ssl::SslVersion;
        let (ca_cert, ca_key) = make_ca_pem_p384();
        let (_, resp) = run_tls_mitm_http1(
            ca_cert,
            ca_key,
            "Mendako E2E P384 CA",
            Some(SslVersion::TLS1_2),
            Some(b"\x08http/1.1"),
            CompiledRulesEngine::default(),
            vec![],
            "p384.test",
            "/",
        )
        .await;
        assert!(resp.contains("200 OK"), "TLS 1.2 P-384 failed: {resp}");
        assert!(resp.contains("origin-ok"), "Missing body: {resp}");
    }

    #[tokio::test]
    async fn mitm_relay_works_with_rsa2048_ca_and_tls13() {
        let (ca_cert, ca_key) = make_ca_pem_rsa2048();
        let (alpn, resp) = run_tls_mitm_http1(
            ca_cert,
            ca_key,
            "Mendako E2E RSA2048 CA",
            None,
            Some(b"\x08http/1.1"),
            CompiledRulesEngine::default(),
            vec![],
            "rsa.test",
            "/",
        )
        .await;
        assert_eq!(alpn.as_deref(), Some("http/1.1"));
        assert!(resp.contains("200 OK"), "TLS 1.3 RSA-2048 failed: {resp}");
        assert!(resp.contains("origin-ok"), "Missing body: {resp}");
    }

    #[tokio::test]
    async fn mitm_relay_serves_internal_proxy_js_asset_from_ram() {
        use crate::rules::ProxyJsAssetConfig;
        let (ca_cert, ca_key) = make_ca_pem();
        let rules = CompiledRulesEngine::compile(
            &[],
            &[ProxyJsAssetConfig {
                id: "js1".into(),
                slug: "hello".into(),
                name: "Hello".into(),
                enabled: true,
                content: "window.__MENDAKO_OK=true;".into(),
                ..Default::default()
            }],
        );
        let (_, resp) = run_tls_mitm_http1(
            ca_cert,
            ca_key,
            "Mendako E2E Test CA",
            None,
            Some(b"\x08http/1.1"),
            rules,
            vec![],
            "hello.internal-proxy",
            "/",
        )
        .await;
        assert!(resp.contains("200 OK"), "JS asset response failed: {resp}");
        assert!(
            resp.contains("window.__MENDAKO_OK=true;"),
            "Missing JS asset body: {resp}"
        );
    }

    #[tokio::test]
    async fn mitm_relay_blocks_request_via_roto_jit_script() {
        use crate::rules::RotoScriptConfig;
        let (ca_cert, ca_key) = make_ca_pem();
        let scripts = vec![RotoScriptConfig {
            id: "r1".into(),
            name: "deny-secret".into(),
            enabled: true,
            priority: 1,
            host_pattern: r"roto\.test$".into(),
            path_pattern: None,
            source: "fn allow(url: String) -> bool { !url.contains(\"/secret\") }".into(),
        }];
        let (_, resp) = run_tls_mitm_http1(
            ca_cert,
            ca_key,
            "Mendako E2E Test CA",
            None,
            Some(b"\x08http/1.1"),
            CompiledRulesEngine::default(),
            scripts,
            "roto.test",
            "/secret",
        )
        .await;
        assert!(resp.contains("403"), "Expected Roto 403 block, got: {resp}");
        assert!(resp.contains("deny-secret"), "Missing Roto script name: {resp}");
    }

    #[test]
    fn browser_profile_user_agent_matches_enum() {
        assert!(browser_profile_user_agent(BrowserProfile::Default).is_none());
        assert!(browser_profile_user_agent(BrowserProfile::Chrome).unwrap().contains("Chrome/"));
        assert!(browser_profile_user_agent(BrowserProfile::Firefox).unwrap().contains("Firefox/"));
        assert!(browser_profile_user_agent(BrowserProfile::Safari).unwrap().contains("Safari/"));
    }

    #[tokio::test]
    async fn mitm_relay_rewrites_mirror_host_location_and_cookies() {
        let (ca_cert_pem, ca_key_pem) = make_ca_pem();
        let (orig_cert_pem, orig_key_pem) = make_origin_pem("x-com--main.dns.test");

        let origin_listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let origin_addr = origin_listener.local_addr().unwrap();
        let mut acceptor_builder = SslAcceptor::mozilla_intermediate(SslMethod::tls()).unwrap();
        acceptor_builder
            .set_certificate(&X509::from_pem(orig_cert_pem.as_bytes()).unwrap())
            .unwrap();
        acceptor_builder
            .set_private_key(&PKey::private_key_from_pem(orig_key_pem.as_bytes()).unwrap())
            .unwrap();
        let origin_acceptor = acceptor_builder.build();

        let origin_task = tokio::spawn(async move {
            let (tcp, _) = origin_listener.accept().await.unwrap();
            let mut tls = boring_accept(&origin_acceptor, tcp).await.unwrap();
            let mut req_buf = [0u8; 2048];
            let n = tls.read(&mut req_buf).await.unwrap();
            let req_text = String::from_utf8_lossy(&req_buf[..n]);
            assert!(
                req_text.to_ascii_lowercase().contains("host: x.com"),
                "Expected upstream Host rewritten to x.com, got:\n{req_text}"
            );
            assert!(
                req_text.contains("Firefox/"),
                "Expected Firefox BrowserProfile User-Agent, got:\n{req_text}"
            );
            let resp = "HTTP/1.1 302 Found\r\nLocation: https://x.com/home\r\nSet-Cookie: sid=abc; Domain=.x.com; Path=/; HttpOnly\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            tls.write_all(resp.as_bytes()).await.unwrap();
            let _ = tls.shutdown().await;
        });

        let runtime = Arc::new(MitmRuntime::new());
        runtime
            .configure(&MitmConfig {
                enabled: true,
                ca_cert_pem: Some(ca_cert_pem),
                ca_key_pem: Some(ca_key_pem),
                leaf_ttl_days: 7,
                leaf_cache_capacity: 64,
                mirror_domain_suffix: Some("dns.test".to_string()),
                egress_browser_profile: BrowserProfile::Firefox,
                ..MitmConfig::default()
            })
            .unwrap();

        let proxy_listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let proxy_addr = proxy_listener.local_addr().unwrap();
        let rt_clone = Arc::clone(&runtime);
        let proxy_task = tokio::spawn(async move {
            let (mut client, _) = proxy_listener.accept().await.unwrap();
            let mut consumed = vec![0u8; 64];
            let n = client.read(&mut consumed).await.unwrap();
            consumed.truncate(n);
            let upstream = TcpStream::connect(origin_addr).await.unwrap();
            rt_clone.relay_tcp(client, consumed, upstream, &orig_cert_pem).await.unwrap();
        });

        let mut conn_builder = SslConnector::builder(SslMethod::tls()).unwrap();
        conn_builder.set_verify(SslVerifyMode::NONE);
        let connector = conn_builder.build();
        let client_cfg = connector.configure().unwrap().verify_hostname(false);

        let tcp = TcpStream::connect(proxy_addr).await.unwrap();
        let mut tls = tokio::time::timeout(
            Duration::from_secs(10),
            boring_connect(client_cfg, Some("x-com--main.dns.test"), tcp),
        )
        .await
        .expect("mirror MITM handshake timed out")
        .expect("mirror MITM handshake failed");

        tls.write_all(
            b"GET / HTTP/1.1\r\nHost: x-com--main.dns.test\r\nConnection: close\r\n\r\n",
        )
        .await
        .unwrap();
        let mut response = String::new();
        let _ = tls.read_to_string(&mut response).await;
        let resp_lower = response.to_ascii_lowercase();
        assert!(
            resp_lower.contains("location: https://x-com--main.dns.test/home"),
            "Expected rewritten mirror Location header, got:\n{response}"
        );
        assert!(
            !resp_lower.contains("domain=.x.com"),
            "Expected Domain=.x.com stripped from Set-Cookie, got:\n{response}"
        );
        assert!(
            resp_lower.contains("sid=abc"),
            "Expected cookie sid=abc preserved, got:\n{response}"
        );

        let _ = origin_task.await;
        let _ = proxy_task.await;
    }
}
