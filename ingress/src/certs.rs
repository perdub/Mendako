use std::collections::HashMap;
use std::sync::{Arc, RwLock};
use std::time::{Duration, Instant};

use rcgen::{
    CertificateParams, DistinguishedName, DnType, ExtendedKeyUsagePurpose, Issuer, KeyPair,
    KeyUsagePurpose, PKCS_ECDSA_P256_SHA256, PKCS_ECDSA_P384_SHA384,
};
use time::OffsetDateTime;
use tracing::info;

use crate::config::{MitmConfig, TlsAlgorithm};

#[derive(Debug, Clone)]
pub struct CachedLeafCert {
    pub host: String,
    pub cert_pem: String,
    pub key_pem: String,
    pub cert_der: Vec<u8>,
    pub key_der: Vec<u8>,
    pub expires_at: Instant,
    pub last_used: Instant,
}

struct CertCacheState {
    issuer: Option<Arc<Issuer<'static, KeyPair>>>,
    ca_cert_pem: Option<String>,
    ca_key_pem: Option<String>,
    algorithm: TlsAlgorithm,
    leaf_ttl: Duration,
    capacity: usize,
    entries: HashMap<String, CachedLeafCert>,
}

impl Default for CertCacheState {
    fn default() -> Self {
        Self {
            issuer: None,
            ca_cert_pem: None,
            ca_key_pem: None,
            algorithm: TlsAlgorithm::EcdsaP256,
            leaf_ttl: Duration::from_secs(14 * 86_400),
            capacity: 4096,
            entries: HashMap::new(),
        }
    }
}

#[derive(Clone, Default)]
pub struct LeafCertStore {
    inner: Arc<RwLock<CertCacheState>>,
}

impl LeafCertStore {
    pub fn new() -> Self {
        Self::default()
    }

    /// Reconfigure the Intermediate CA (kept strictly in RAM) and leaf certificate settings.
    /// Automatically clears the leaf cache when the CA or signing algorithm changes.
    pub fn configure(&self, cfg: &MitmConfig) -> Result<(), String> {
        let cert_pem = cfg
            .ca_cert_pem
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty());
        let key_pem = cfg
            .ca_key_pem
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty());

        let new_ttl_days = cfg.leaf_ttl_days.clamp(1, 30);
        let new_ttl = Duration::from_secs(u64::from(new_ttl_days) * 86_400);
        let new_capacity = cfg.leaf_cache_capacity.clamp(64, 65_536);

        let mut guard = self
            .inner
            .write()
            .map_err(|_| "LeafCertStore lock poisoned".to_string())?;

        let ca_changed = guard.ca_cert_pem.as_deref() != cert_pem
            || guard.ca_key_pem.as_deref() != key_pem
            || guard.algorithm != cfg.leaf_key_algorithm
            || guard.leaf_ttl != new_ttl
            || guard.capacity > new_capacity;

        if ca_changed {
            match (cert_pem, key_pem) {
                (Some(c_pem), Some(k_pem)) => {
                    let key_pair = KeyPair::from_pem(k_pem)
                        .map_err(|e| format!("Invalid MITM CA private key PEM: {e}"))?;
                    let issuer = Issuer::from_ca_cert_pem(c_pem, key_pair)
                        .map_err(|e| format!("Invalid MITM CA certificate PEM: {e}"))?;
                    guard.issuer = Some(Arc::new(issuer));
                    guard.ca_cert_pem = Some(c_pem.to_string());
                    guard.ca_key_pem = Some(k_pem.to_string());
                    info!(
                        algorithm = ?cfg.leaf_key_algorithm,
                        ttl_days = new_ttl_days,
                        "Loaded MITM Intermediate CA into RAM"
                    );
                }
                _ => {
                    guard.issuer = None;
                    guard.ca_cert_pem = None;
                    guard.ca_key_pem = None;
                }
            }
            let cleared = guard.entries.len();
            guard.entries.clear();
            if cleared > 0 {
                info!(cleared, "Cleared leaf cert cache after MITM CA/algorithm change");
            }
        }

        guard.algorithm = cfg.leaf_key_algorithm;
        guard.leaf_ttl = new_ttl;
        guard.capacity = new_capacity;
        Ok(())
    }

    pub fn has_ca(&self) -> bool {
        self.inner
            .read()
            .map(|g| g.issuer.is_some())
            .unwrap_or(false)
    }

    pub fn len(&self) -> usize {
        self.inner.read().map(|g| g.entries.len()).unwrap_or(0)
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// Clear all cached leaf certificates immediately (e.g. after CA reissue).
    pub fn clear(&self) -> usize {
        if let Ok(mut guard) = self.inner.write() {
            let count = guard.entries.len();
            guard.entries.clear();
            info!(cleared = count, "Cleared MITM leaf certificate cache");
            count
        } else {
            0
        }
    }

    /// Get a cached leaf certificate for `host` or sign a new one in RAM with the Intermediate CA.
    pub fn get_or_issue(&self, raw_host: &str) -> Result<CachedLeafCert, String> {
        let host = raw_host.trim().trim_end_matches('.').to_ascii_lowercase();
        if host.is_empty() {
            return Err("Empty host for leaf certificate".to_string());
        }

        let now = Instant::now();
        // Fast path: cache hit
        if let Ok(mut guard) = self.inner.write()
            && let Some(entry) = guard.entries.get_mut(&host)
        {
            if entry.expires_at > now + Duration::from_secs(3600) {
                entry.last_used = now;
                return Ok(entry.clone());
            }
            guard.entries.remove(&host);
        }

        // Snapshot issuer & config outside lock while generating keypair & signing
        let (issuer, alg, ttl, capacity) = {
            let guard = self
                .inner
                .read()
                .map_err(|_| "LeafCertStore lock poisoned".to_string())?;
            let issuer = guard
                .issuer
                .clone()
                .ok_or_else(|| "MITM Intermediate CA is not configured".to_string())?;
            (issuer, guard.algorithm, guard.leaf_ttl, guard.capacity)
        };

        let leaf_key = match alg {
            TlsAlgorithm::EcdsaP256 => KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256)
                .map_err(|e| format!("ECDSA P-256 key generation failed: {e}"))?,
            TlsAlgorithm::EcdsaP384 => KeyPair::generate_for(&PKCS_ECDSA_P384_SHA384)
                .map_err(|e| format!("ECDSA P-384 key generation failed: {e}"))?,
            TlsAlgorithm::Rsa2048 => {
                use rama::tls::boring::core::{pkey::PKey, rsa::Rsa};
                let pem = Rsa::generate(2048)
                    .and_then(PKey::from_rsa)
                    .and_then(|key| key.private_key_to_pem_pkcs8())
                    .map_err(|e| format!("RSA-2048 key generation failed: {e}"))?;
                KeyPair::from_pem(std::str::from_utf8(&pem).map_err(|e| e.to_string())?)
                    .map_err(|e| format!("RSA-2048 key import failed: {e}"))?
            }
        };

        let mut params = CertificateParams::new(vec![host.clone()])
            .map_err(|e| format!("Invalid SAN '{host}' for leaf cert: {e}"))?;
        let mut dn = DistinguishedName::new();
        dn.push(DnType::CommonName, &host);
        params.distinguished_name = dn;
        params.key_usages = vec![
            KeyUsagePurpose::DigitalSignature,
            KeyUsagePurpose::KeyEncipherment,
        ];
        params.extended_key_usages = vec![ExtendedKeyUsagePurpose::ServerAuth];

        let not_before = OffsetDateTime::now_utc() - time::Duration::minutes(5);
        let not_after = OffsetDateTime::now_utc()
            + time::Duration::seconds(ttl.as_secs().min(i64::MAX as u64) as i64);
        params.not_before = not_before;
        params.not_after = not_after;

        let cert = params
            .signed_by(&leaf_key, &issuer)
            .map_err(|e| format!("Failed signing leaf cert for '{host}': {e}"))?;

        let cached = CachedLeafCert {
            host: host.clone(),
            cert_pem: cert.pem(),
            key_pem: leaf_key.serialize_pem(),
            cert_der: cert.der().to_vec(),
            key_der: leaf_key.serialize_der(),
            expires_at: now + ttl,
            last_used: now,
        };

        if let Ok(mut guard) = self.inner.write() {
            if !guard.issuer.as_ref().is_some_and(|current| Arc::ptr_eq(current, &issuer)) {
                return Err("CA changed during leaf issuance".into());
            }
            if guard.entries.len() >= capacity {
                evict_oldest(&mut guard.entries, (capacity / 8).max(1));
            }
            guard.entries.insert(host, cached.clone());
        }

        Ok(cached)
    }
}

fn evict_oldest(entries: &mut HashMap<String, CachedLeafCert>, count: usize) {
    let mut keys: Vec<(String, Instant)> = entries
        .iter()
        .map(|(k, v)| (k.clone(), v.last_used))
        .collect();
    keys.sort_by_key(|(_, ts)| *ts);
    for (k, _) in keys.into_iter().take(count) {
        entries.remove(&k);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use rcgen::{BasicConstraints, IsCa};

    fn make_test_ca() -> (String, String) {
        let mut params = CertificateParams::default();
        params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
        let mut dn = DistinguishedName::new();
        dn.push(DnType::CommonName, "Mendako Test CA");
        params.distinguished_name = dn;
        params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign];
        let key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
        let cert = params.self_signed(&key).unwrap();
        (cert.pem(), key.serialize_pem())
    }

    #[test]
    fn issues_and_caches_leaf_certificate() {
        let (ca_cert, ca_key) = make_test_ca();
        let store = LeafCertStore::new();
        let cfg = MitmConfig {
            enabled: true,
            leaf_key_algorithm: TlsAlgorithm::EcdsaP256,
            ca_cert_pem: Some(ca_cert),
            ca_key_pem: Some(ca_key),
            leaf_ttl_days: 7,
            leaf_cache_capacity: 128,
            ..MitmConfig::default()
        };
        store.configure(&cfg).unwrap();
        assert!(store.has_ca());

        let first = store.get_or_issue("ChatGPT.com.").unwrap();
        let second = store.get_or_issue("chatgpt.com").unwrap();
        assert_eq!(first.cert_der, second.cert_der);
        assert_eq!(store.len(), 1);

        let mut shorter = cfg.clone();
        shorter.leaf_ttl_days = 1;
        store.configure(&shorter).unwrap();
        assert!(store.is_empty());
        assert_ne!(first.cert_der, store.get_or_issue("chatgpt.com").unwrap().cert_der);

        shorter.leaf_key_algorithm = serde_json::from_str(r#""rsa_2048""#).unwrap();
        assert_eq!(shorter.leaf_key_algorithm, TlsAlgorithm::Rsa2048);
        store.configure(&shorter).unwrap();
        let rsa = store.get_or_issue("example.test").unwrap();
        let key = rama::tls::boring::core::pkey::PKey::private_key_from_pem(rsa.key_pem.as_bytes()).unwrap();
        assert_eq!(key.rsa().unwrap().size(), 256);

        let cleared = store.clear();
        assert_eq!(cleared, 1);
        assert!(store.is_empty());
    }
}
