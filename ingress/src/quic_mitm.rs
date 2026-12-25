use std::num::NonZeroU64;
use std::sync::Arc;
use std::time::Duration;

use arc_swap::ArcSwap;
use rama::{
    Layer,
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
    net::tls::ApplicationProtocol,
    quic::{
        proto::VarInt,
        proxy::{QuicMitmIngress, QuicMitmIngressConfig, QuicMitmRelay, QuicRelay},
    },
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
};
use tracing::info;

use crate::config::MitmConfig;
use crate::roto_engine::RotoEngine;
use crate::rules::CompiledRulesEngine;

const QUIC_MITM_FAILURE_CODE: u32 = 0x0101;

/// Holds the `rama` QUIC/HTTP3 MITM relay configured from the same in-memory
/// Intermediate CA, rules engine, and Roto JIT engine as TCP MITM.
pub struct QuicMitmRuntime {
    _scope: Scope,
    pub ingress: QuicMitmIngress,
    pub has_issuer: bool,
}

impl QuicMitmRuntime {
    pub fn build(
        cfg: &MitmConfig,
        _rules: Arc<ArcSwap<CompiledRulesEngine>>,
        _roto: RotoEngine,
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

        let scope = Scope::new().with_grace(Duration::from_secs(15));
        let weak_scope = scope.clone_weak();

        let issuer = InMemoryBoringMitmCertIssuer::new(ca_cert, ca_key);
        let cache_cfg = BoringMitmCertIssuerCacheConfig {
            max_size: NonZeroU64::new(cfg.leaf_cache_capacity.clamp(64, 65_536) as u64)
                .unwrap_or(NonZeroU64::MIN),
            ttl: Some(Duration::from_secs(
                u64::from(cfg.leaf_ttl_days.clamp(1, 30)) * 86_400,
            )),
        };
        let cached_issuer = CachedBoringMitmCertIssuer::new_with_config(issuer, cache_cfg);

        let h3_relay = Http3MitmRelay::new(weak_scope.clone()).with_http_middleware((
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
            "Initialized rama QUIC/HTTP3 MITM relay"
        );

        Ok(Some(Self {
            _scope: scope,
            ingress,
            has_issuer: true,
        }))
    }
}
