use std::convert::Infallible;
use std::num::NonZeroU64;
use std::sync::Arc;
use std::time::Duration;

use arc_swap::ArcSwap;
use rama::{
    Layer, Service, ServiceInput,
    graceful::Scope,
    http::{
        layer::{
            compression::{MirrorDecompressed, stream::StreamCompressionLayer},
            decompression::DecompressionLayer,
            map_response_body::MapResponseBodyLayer,
        },
        proxy::mitm::{DefaultErrorResponse, HttpMitmRelay},
    },
    io::BridgeIo,
    layer::{ArcLayer, ConsumeErrLayer, MapOutputLayer},
    net::{http::server::HttpPeekRouter, proxy::IoForwardService},
    service::BoxService,
    tls::{
        boring::{
            core::{pkey::PKey, x509::X509},
            proxy::{
                TlsMitmRelay,
                cert_issuer::{BoringMitmCertIssuerCacheConfig, InMemoryBoringMitmCertIssuer},
            },
        },
        server::PeekTlsClientHelloService,
    },
};
use tokio::net::TcpStream;
use tracing::{info, warn};

use crate::config::MitmConfig;
use crate::rules::CompiledRulesEngine;

type MitmBridge = BridgeIo<ServiceInput<TcpStream>, ServiceInput<TcpStream>>;
type MitmBoxService = BoxService<MitmBridge, (), Infallible>;

struct ActiveMitm {
    _scope: Scope,
    service: MitmBoxService,
    ca_cert_pem: String,
    ca_key_pem: String,
    cache_capacity: usize,
    leaf_ttl_days: u32,
}

/// Manages the in-memory `rama` BoringSSL TLS/HTTP MITM relay pipeline.
/// Rebuilds atomically whenever the Intermediate CA, cache config, or clear request arrives.
pub struct MitmRuntime {
    active: ArcSwap<Option<ActiveMitm>>,
    rules: Arc<ArcSwap<CompiledRulesEngine>>,
    last_cfg: std::sync::Mutex<Option<MitmConfig>>,
}

impl Default for MitmRuntime {
    fn default() -> Self {
        Self::new()
    }
}

impl MitmRuntime {
    pub fn new() -> Self {
        Self {
            active: ArcSwap::from_pointee(None),
            rules: Arc::new(ArcSwap::from_pointee(CompiledRulesEngine::default())),
            last_cfg: std::sync::Mutex::new(None),
        }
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

        if !cfg.enabled {
            self.active.store(Arc::new(None));
            return Ok(());
        }

        let cert_pem = match cfg.ca_cert_pem.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
            Some(s) => s,
            None => {
                self.active.store(Arc::new(None));
                warn!("MITM enabled in config, but no Intermediate CA certificate PEM was provided");
                return Ok(());
            }
        };
        let key_pem = match cfg.ca_key_pem.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
            Some(s) => s,
            None => {
                self.active.store(Arc::new(None));
                warn!("MITM enabled in config, but no Intermediate CA private key PEM was provided");
                return Ok(());
            }
        };

        let cache_capacity = cfg.leaf_cache_capacity.clamp(64, 65_536);
        let leaf_ttl_days = cfg.leaf_ttl_days.clamp(1, 30);

        if let Some(existing) = self.active.load().as_ref()
            && existing.ca_cert_pem == cert_pem
            && existing.ca_key_pem == key_pem
            && existing.cache_capacity == cache_capacity
            && existing.leaf_ttl_days == leaf_ttl_days
        {
            return Ok(());
        }

        let built = build_active_mitm(cert_pem, key_pem, cache_capacity, leaf_ttl_days)?;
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
                cert_pem,
                key_pem,
                cfg.leaf_cache_capacity.clamp(64, 65_536),
                cfg.leaf_ttl_days.clamp(1, 30),
            )?;
            self.active.store(Arc::new(Some(built)));
            info!("Rebuilt rama MITM relay to clear issuer & acceptor caches");
        }
        Ok(())
    }

    pub async fn relay_tcp(
        &self,
        client: TcpStream,
        upstream: TcpStream,
    ) -> Result<(), String> {
        let guard = self.active.load_full();
        let active = guard
            .as_ref()
            .as_ref()
            .ok_or_else(|| "MITM relay is not ready (enable MITM and issue Intermediate CA)".to_string())?;

        let bridge = BridgeIo::io(ServiceInput::new(client), ServiceInput::new(upstream));
        let _ = active.service.serve(bridge).await;
        Ok(())
    }
}

fn build_active_mitm(
    cert_pem: &str,
    key_pem: &str,
    cache_capacity: usize,
    leaf_ttl_days: u32,
) -> Result<ActiveMitm, String> {
    let ca_cert = X509::from_pem(cert_pem.as_bytes())
        .map_err(|e| format!("Failed parsing MITM CA certificate PEM for BoringSSL: {e}"))?;
    let ca_key = PKey::private_key_from_pem(key_pem.as_bytes())
        .map_err(|e| format!("Failed parsing MITM CA private key PEM for BoringSSL: {e}"))?;

    let scope = Scope::new().with_grace(Duration::from_secs(15));
    let weak_scope = scope.clone_weak();

    let http_mitm_relay = HttpMitmRelay::new(weak_scope.clone()).with_http_middleware((
        ConsumeErrLayer::trace_as_debug().with_response(DefaultErrorResponse::new()),
        MapResponseBodyLayer::new_boxed_streaming_body(),
        StreamCompressionLayer::new()
            .with_compress_predicate(MirrorDecompressed::new())
            .with_enforce_not_acceptable(false),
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

    let app_mitm_relay =
        PeekTlsClientHelloService::new(tls_mitm_relay.into_layer(maybe_http_relay.clone()))
            .with_fallback(maybe_http_relay);

    let service = ConsumeErrLayer::trace_as_debug()
        .into_layer(app_mitm_relay)
        .boxed();

    Ok(ActiveMitm {
        _scope: scope,
        service,
        ca_cert_pem: cert_pem.to_string(),
        ca_key_pem: key_pem.to_string(),
        cache_capacity,
        leaf_ttl_days,
    })
}
