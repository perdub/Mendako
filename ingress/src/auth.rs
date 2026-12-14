use std::collections::HashSet;
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr};
use std::str::FromStr;
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use arc_swap::ArcSwap;
use dashmap::DashMap;
use hmac::{Hmac, Mac};
use sha2::{Digest, Sha256};

use crate::config::{AuthConfig, ListenersConfig};

type HmacSha256 = Hmac<Sha256>;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum IpNetKey {
    V4(u32),
    V6(u128),
}

impl IpNetKey {
    pub fn from_ip(ip: IpAddr, ipv4_prefix_len: u8) -> Self {
        match ip.to_canonical() {
            IpAddr::V4(v4) => {
                let p = ipv4_prefix_len.clamp(24, 32);
                let mask = if p == 0 { 0 } else { !0u32 << (32 - p) };
                Self::V4(u32::from(v4) & mask)
            }
            IpAddr::V6(v6) => Self::V6(u128::from(v6)),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
struct AuthKey {
    net: IpNetKey,
    sni: Option<String>,
}

#[derive(Debug, Clone)]
struct Ipv6MaskedHmacSpec {
    net_base: u128,
    net_mask: u128,
    top_mask_in_addr: u128,
    top_expected_in_addr: u128,
    bottom_mask_in_addr: u128,
    bottom_expected_in_addr: u128,
    bottom_bits: u8,
    hash_raw_mask: u64,
}

#[derive(Debug, Clone)]
struct Ipv4SubnetSpec {
    net_base: u32,
    net_mask: u32,
    host_bits: u8,
}

#[derive(Debug, Clone)]
struct CompiledAuthConfig {
    ipv6_hmac: Option<Ipv6MaskedHmacSpec>,
    ipv4_subnet: Option<Ipv4SubnetSpec>,
    ipv4_hmac_auth: bool,
    hmac_secret: Option<Vec<u8>>,
    window_secs: u64,
    ipv4_cgnat_prefix_len: u8,
    sliding_extend_secs: u64,
    max_allowed_entries: usize,
    alt_port_grants_auth: bool,
    alt_ports: HashSet<u16>,
}

pub struct ClientAuthStore {
    compiled: ArcSwap<CompiledAuthConfig>,
    allowed: DashMap<AuthKey, Instant>,
}

impl ClientAuthStore {
    pub fn new(auth: &AuthConfig, listeners: &ListenersConfig) -> Self {
        Self {
            compiled: ArcSwap::from_pointee(compile_auth_config(auth, listeners)),
            allowed: DashMap::new(),
        }
    }

    pub fn update(&self, auth: &AuthConfig, listeners: &ListenersConfig) {
        self.compiled
            .store(Arc::new(compile_auth_config(auth, listeners)));
    }

    pub fn prune_expired(&self) -> usize {
        let now = Instant::now();
        let before = self.allowed.len();
        self.allowed.retain(|_, exp| *exp > now);
        before.saturating_sub(self.allowed.len())
    }

    pub fn allow_client(
        &self,
        ip_str: &str,
        sni: Option<&str>,
        ttl_secs: u64,
    ) -> Result<(), String> {
        let ip = IpAddr::from_str(ip_str.trim())
            .map_err(|e| format!("Invalid client IP '{ip_str}': {e}"))?;
        let cfg = self.compiled.load();
        let net = IpNetKey::from_ip(ip, cfg.ipv4_cgnat_prefix_len);
        let norm_sni = normalize_opt_sni(sni);
        let key = AuthKey { net, sni: norm_sni };

        let ttl = if ttl_secs == 0 {
            cfg.sliding_extend_secs.max(60)
        } else {
            ttl_secs
        };
        let exp = Instant::now() + Duration::from_secs(ttl);

        if !self.allowed.contains_key(&key) && self.allowed.len() >= cfg.max_allowed_entries {
            self.prune_expired();
            if self.allowed.len() >= cfg.max_allowed_entries {
                return Err(format!(
                    "Client auth whitelist full ({} entries)",
                    cfg.max_allowed_entries
                ));
            }
        }

        self.allowed.insert(key, exp);
        Ok(())
    }

    pub fn is_authorized(
        &self,
        peer_ip: IpAddr,
        local_dst_ip: IpAddr,
        local_port: u16,
        sni: Option<&str>,
    ) -> bool {
        let cfg = self.compiled.load();
        let norm_sni = normalize_opt_sni(sni);
        let unix_now = current_unix_secs();

        // Tier 1: Stateless IPv6 masked-IID HMAC token on destination local IP
        if let Some(spec) = cfg.ipv6_hmac.as_ref()
            && let Some(secret) = cfg.hmac_secret.as_deref()
            && let IpAddr::V6(dst_v6) = canonical_or_v6(local_dst_ip)
            && verify_ipv6_hmac(spec, secret, dst_v6, cfg.window_secs, unix_now, norm_sni.as_deref())
        {
            return true;
        }

        // Optional Tier 1b: IPv4 allocated subnet HMAC (if explicitly enabled with secret)
        if cfg.ipv4_hmac_auth
            && let Some(spec) = cfg.ipv4_subnet.as_ref()
            && let Some(secret) = cfg.hmac_secret.as_deref()
            && spec.host_bits >= 4
            && let IpAddr::V4(dst_v4) = local_dst_ip.to_canonical()
            && verify_ipv4_hmac(spec, secret, dst_v4, cfg.window_secs, unix_now, norm_sni.as_deref())
        {
            return true;
        }

        // Tier 2: Dynamic DNS-whitelist (IPv4 CGNAT prefix or IPv6 /128) with sliding TTL
        let net = IpNetKey::from_ip(peer_ip, cfg.ipv4_cgnat_prefix_len);
        let now = Instant::now();
        let slide_target = now + Duration::from_secs(cfg.sliding_extend_secs);

        if let Some(ref sni_str) = norm_sni
            && let Some(mut entry) = self.allowed.get_mut(&AuthKey {
                net,
                sni: Some(sni_str.clone()),
            })
            && *entry.value() > now
        {
            if *entry.value() < slide_target {
                *entry.value_mut() = slide_target;
            }
            return true;
        }

        if let Some(mut entry) = self.allowed.get_mut(&AuthKey { net, sni: None })
            && *entry.value() > now
        {
            if *entry.value() < slide_target {
                *entry.value_mut() = slide_target;
            }
            return true;
        }

        // Tier 3: Explicit alt-port authorization (when enabled in settings)
        if cfg.alt_port_grants_auth && cfg.alt_ports.contains(&local_port) {
            return true;
        }

        false
    }

    pub fn compute_ipv6_token(&self, sni: Option<&str>, unix_ts: u64) -> Result<String, String> {
        let cfg = self.compiled.load();
        let spec = cfg
            .ipv6_hmac
            .as_ref()
            .ok_or_else(|| "ipv6_hmac_prefix is not configured".to_string())?;
        let secret = cfg
            .hmac_secret
            .as_deref()
            .filter(|s| !s.is_empty())
            .ok_or_else(|| "ipv6_hmac_secret is not configured".to_string())?;

        let norm = normalize_opt_sni(sni);
        let key = norm.as_deref().unwrap_or("*");
        let ts = if unix_ts == 0 {
            current_unix_secs()
        } else {
            unix_ts
        };
        let bucket = ts / cfg.window_secs;
        let ip = generate_ipv6_for_bucket(spec, secret, bucket, key);
        Ok(ip.to_string())
    }

    pub fn compute_ipv4_target(&self, sni: Option<&str>, unix_ts: u64) -> Result<String, String> {
        let cfg = self.compiled.load();
        let spec = cfg
            .ipv4_subnet
            .as_ref()
            .ok_or_else(|| "ipv4_subnet is not configured".to_string())?;

        let norm = normalize_opt_sni(sni);
        let key = norm.as_deref().unwrap_or("*");
        let ts = if unix_ts == 0 {
            current_unix_secs()
        } else {
            unix_ts
        };
        let bucket = ts / cfg.window_secs;
        let ip = generate_ipv4_for_bucket(spec, cfg.hmac_secret.as_deref(), bucket, key);
        Ok(ip.to_string())
    }
}

fn compile_auth_config(auth: &AuthConfig, listeners: &ListenersConfig) -> CompiledAuthConfig {
    let ipv6_hmac = auth
        .ipv6_hmac_prefix
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .and_then(|cidr| parse_ipv6_masked_spec(cidr, auth));

    let ipv4_subnet = auth
        .ipv4_subnet
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .and_then(parse_ipv4_subnet_spec);

    let hmac_secret = auth
        .ipv6_hmac_secret
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|s| s.as_bytes().to_vec());

    let mut alt_ports = HashSet::new();
    for raw in [&listeners.alt_tls_listen, &listeners.alt_quic_listen] {
        if let Some(addr_str) = raw.as_deref().map(str::trim).filter(|s| !s.is_empty())
            && let Ok(sa) = SocketAddr::from_str(addr_str)
        {
            alt_ports.insert(sa.port());
        }
    }

    CompiledAuthConfig {
        ipv6_hmac,
        ipv4_subnet,
        ipv4_hmac_auth: auth.ipv4_hmac_auth,
        hmac_secret,
        window_secs: auth.ipv6_window_secs.clamp(60, 86_400),
        ipv4_cgnat_prefix_len: auth.ipv4_cgnat_prefix_len.clamp(24, 32),
        sliding_extend_secs: auth.sliding_extend_secs.max(10),
        max_allowed_entries: auth.max_allowed_entries.clamp(64, 1_000_000),
        alt_port_grants_auth: auth.alt_port_grants_auth,
        alt_ports,
    }
}

fn parse_ipv6_masked_spec(cidr: &str, auth: &AuthConfig) -> Option<Ipv6MaskedHmacSpec> {
    let (ip_part, len_part) = match cidr.split_once('/') {
        Some((a, b)) => (a.trim(), Some(b.trim())),
        None => (cidr.trim(), None),
    };
    let addr = Ipv6Addr::from_str(ip_part).ok()?;
    let prefix_len: u8 = match len_part {
        Some(l) => l.parse().ok()?,
        None => 64,
    };
    if prefix_len > 120 {
        return None;
    }

    let avail_host_bits = 128 - prefix_len;
    if avail_host_bits < 4 {
        return None;
    }

    let max_fixed = avail_host_bits - 4;
    let top_bits = auth.ipv6_iid_top_fixed_bits.min(max_fixed);
    let bottom_bits = auth.ipv6_iid_bottom_fixed_bits.min(max_fixed - top_bits);
    let hash_bits = avail_host_bits - top_bits - bottom_bits;

    let top_val = parse_hex_u64(&auth.ipv6_iid_top_fixed_value).unwrap_or(0);
    let bottom_val = parse_hex_u64(&auth.ipv6_iid_bottom_fixed_value).unwrap_or(0);

    let net_mask = mask_bits_u128_prefix(prefix_len);
    let net_base = u128::from(addr) & net_mask;

    let top_shift = bottom_bits + hash_bits;
    let top_raw_mask = mask_bits_u64(top_bits) as u128;
    let bottom_raw_mask = mask_bits_u64(bottom_bits) as u128;

    let top_mask_in_addr = top_raw_mask << top_shift;
    let top_expected_in_addr = ((top_val & mask_bits_u64(top_bits)) as u128) << top_shift;

    let bottom_mask_in_addr = bottom_raw_mask;
    let bottom_expected_in_addr = (bottom_val & mask_bits_u64(bottom_bits)) as u128;

    Some(Ipv6MaskedHmacSpec {
        net_base,
        net_mask,
        top_mask_in_addr,
        top_expected_in_addr,
        bottom_mask_in_addr,
        bottom_expected_in_addr,
        bottom_bits,
        hash_raw_mask: mask_bits_u64(hash_bits),
    })
}

fn parse_ipv4_subnet_spec(cidr: &str) -> Option<Ipv4SubnetSpec> {
    let (ip_part, len_part) = match cidr.split_once('/') {
        Some((a, b)) => (a.trim(), Some(b.trim())),
        None => (cidr.trim(), None),
    };
    let addr = Ipv4Addr::from_str(ip_part).ok()?;
    let prefix_len: u8 = match len_part {
        Some(l) => l.parse().ok()?,
        None => 32,
    };
    if prefix_len > 32 {
        return None;
    }

    let net_mask = if prefix_len == 0 {
        0
    } else {
        !0u32 << (32 - prefix_len)
    };
    let net_base = u32::from(addr) & net_mask;

    Some(Ipv4SubnetSpec {
        net_base,
        net_mask,
        host_bits: 32 - prefix_len,
    })
}

fn verify_ipv6_hmac(
    spec: &Ipv6MaskedHmacSpec,
    secret: &[u8],
    dst: Ipv6Addr,
    window_secs: u64,
    unix_now: u64,
    sni: Option<&str>,
) -> bool {
    let x = u128::from(dst);
    if (x & spec.net_mask) != spec.net_base {
        return false;
    }
    if (x & spec.top_mask_in_addr) != spec.top_expected_in_addr {
        return false;
    }
    if (x & spec.bottom_mask_in_addr) != spec.bottom_expected_in_addr {
        return false;
    }

    let candidate_hash = ((x >> spec.bottom_bits) as u64) & spec.hash_raw_mask;
    let bucket = unix_now / window_secs;
    let buckets = [bucket, bucket.saturating_sub(1), bucket.saturating_add(1)];

    if let Some(domain) = sni {
        for b in buckets {
            let expected = hmac_hash_u64(secret, b, domain) & spec.hash_raw_mask;
            if expected == candidate_hash {
                return true;
            }
        }
    }

    for b in buckets {
        let expected = hmac_hash_u64(secret, b, "*") & spec.hash_raw_mask;
        if expected == candidate_hash {
            return true;
        }
    }

    false
}

fn generate_ipv6_for_bucket(
    spec: &Ipv6MaskedHmacSpec,
    secret: &[u8],
    bucket: u64,
    key: &str,
) -> Ipv6Addr {
    let hash_val = hmac_hash_u64(secret, bucket, key) & spec.hash_raw_mask;
    let full = spec.net_base
        | spec.top_expected_in_addr
        | ((hash_val as u128) << spec.bottom_bits)
        | spec.bottom_expected_in_addr;
    Ipv6Addr::from(full)
}

fn verify_ipv4_hmac(
    spec: &Ipv4SubnetSpec,
    secret: &[u8],
    dst: Ipv4Addr,
    window_secs: u64,
    unix_now: u64,
    sni: Option<&str>,
) -> bool {
    let x = u32::from(dst);
    if (x & spec.net_mask) != spec.net_base {
        return false;
    }

    let bucket = unix_now / window_secs;
    let buckets = [bucket, bucket.saturating_sub(1), bucket.saturating_add(1)];

    if let Some(domain) = sni {
        for b in buckets {
            if generate_ipv4_for_bucket(spec, Some(secret), b, domain) == dst {
                return true;
            }
        }
    }

    for b in buckets {
        if generate_ipv4_for_bucket(spec, Some(secret), b, "*") == dst {
            return true;
        }
    }

    false
}

fn generate_ipv4_for_bucket(
    spec: &Ipv4SubnetSpec,
    secret: Option<&[u8]>,
    bucket: u64,
    key: &str,
) -> Ipv4Addr {
    if spec.host_bits == 0 {
        return Ipv4Addr::from(spec.net_base);
    }

    let hash = match secret {
        Some(sec) if !sec.is_empty() => hmac_hash_u64(sec, bucket, key),
        _ => sha256_hash_u64(bucket, key),
    };

    let host_count = 1u64 << spec.host_bits;
    let host_offset = if spec.host_bits >= 2 {
        let usable = host_count - 2;
        1 + (hash % usable)
    } else {
        hash % host_count
    };

    Ipv4Addr::from(spec.net_base | (host_offset as u32))
}

fn hmac_hash_u64(secret: &[u8], bucket: u64, key: &str) -> u64 {
    let mut mac = HmacSha256::new_from_slice(secret).expect("HMAC-SHA256 supports any key size");
    let msg = format!("{bucket}:{key}");
    mac.update(msg.as_bytes());
    let digest = mac.finalize().into_bytes();
    let mut bytes = [0u8; 8];
    bytes.copy_from_slice(&digest[..8]);
    u64::from_be_bytes(bytes)
}

fn sha256_hash_u64(bucket: u64, key: &str) -> u64 {
    let mut hasher = Sha256::new();
    hasher.update(format!("{bucket}:{key}").as_bytes());
    let digest = hasher.finalize();
    let mut bytes = [0u8; 8];
    bytes.copy_from_slice(&digest[..8]);
    u64::from_be_bytes(bytes)
}

fn normalize_opt_sni(sni: Option<&str>) -> Option<String> {
    let s = sni?.trim().trim_end_matches('.');
    if s.is_empty() || s == "*" {
        None
    } else {
        Some(s.to_ascii_lowercase())
    }
}

fn parse_hex_u64(raw: &str) -> Option<u64> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Some(0);
    }
    let hex = trimmed
        .strip_prefix("0x")
        .or_else(|| trimmed.strip_prefix("0X"))
        .unwrap_or(trimmed);
    u64::from_str_radix(hex, 16).ok()
}

fn mask_bits_u64(bits: u8) -> u64 {
    match bits {
        0 => 0,
        64.. => u64::MAX,
        n => (1u64 << n) - 1,
    }
}

fn mask_bits_u128_prefix(prefix_len: u8) -> u128 {
    match prefix_len {
        0 => 0,
        128.. => u128::MAX,
        n => !0u128 << (128 - n),
    }
}

fn canonical_or_v6(ip: IpAddr) -> IpAddr {
    ip.to_canonical()
}

fn current_unix_secs() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs())
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_auth_cfg() -> AuthConfig {
        AuthConfig {
            ipv4_subnet: Some("198.51.100.0/24".to_string()),
            ipv4_hmac_auth: false,
            ipv6_hmac_prefix: Some("2a12:bec4:1bb0:dfc::/64".to_string()),
            ipv6_iid_top_fixed_bits: 8,
            ipv6_iid_top_fixed_value: "67".to_string(),
            ipv6_iid_bottom_fixed_bits: 8,
            ipv6_iid_bottom_fixed_value: "67".to_string(),
            ipv6_hmac_secret: Some("super-secret-hmac-key".to_string()),
            ipv6_window_secs: 3600,
            ipv4_cgnat_prefix_len: 24,
            sliding_extend_secs: 300,
            max_allowed_entries: 1024,
            alt_port_grants_auth: false,
        }
    }

    #[test]
    fn ipv6_masked_iid_67_67_verifies_across_adjacent_buckets_and_rejects_nginx_ip() {
        let cfg = sample_auth_cfg();
        let store = ClientAuthStore::new(&cfg, &ListenersConfig::default());
        let now = current_unix_secs();

        let token_ip_str = store.compute_ipv6_token(Some("ChatGPT.com"), now).unwrap();
        let token_ip = Ipv6Addr::from_str(&token_ip_str).unwrap();
        let segs = token_ip.segments();
        assert_eq!(segs[4] >> 8, 0x67, "top 8 bits of IID must equal 0x67: {token_ip_str}");
        assert_eq!(segs[7] & 0x00ff, 0x67, "bottom 8 bits of IID must equal 0x67: {token_ip_str}");

        assert!(store.is_authorized(
            IpAddr::V4(Ipv4Addr::new(1, 2, 3, 4)),
            IpAddr::V6(token_ip),
            443,
            Some("chatgpt.com"),
        ));

        // Wrong SNI for domain-scoped token must reject (unless Tier 2 allows)
        assert!(!store.is_authorized(
            IpAddr::V4(Ipv4Addr::new(1, 2, 3, 4)),
            IpAddr::V6(token_ip),
            443,
            Some("other.example"),
        ));

        // Previous hour bucket token still passes (bucket - 1)
        let prev_ip = Ipv6Addr::from_str(
            &store
                .compute_ipv6_token(Some("chatgpt.com"), now.saturating_sub(3600))
                .unwrap(),
        )
        .unwrap();
        assert!(store.is_authorized(
            IpAddr::V4(Ipv4Addr::new(9, 9, 9, 9)),
            IpAddr::V6(prev_ip),
            443,
            Some("chatgpt.com"),
        ));

        // Wildcard token matches any SNI
        let wild_ip =
            Ipv6Addr::from_str(&store.compute_ipv6_token(None, now).unwrap()).unwrap();
        assert!(store.is_authorized(
            IpAddr::V4(Ipv4Addr::new(9, 9, 9, 9)),
            IpAddr::V6(wild_ip),
            443,
            Some("claude.ai"),
        ));

        // NGINX ::2 inside same /64 is NOT HMAC-authorized
        let nginx_ip = Ipv6Addr::from_str("2a12:bec4:1bb0:dfc::2").unwrap();
        assert!(!store.is_authorized(
            IpAddr::V4(Ipv4Addr::new(9, 9, 9, 9)),
            IpAddr::V6(nginx_ip),
            443,
            Some("chatgpt.com"),
        ));
    }

    #[test]
    fn ipv4_subnet_and_cgnat_sliding_whitelist_work() {
        let cfg = sample_auth_cfg();
        let store = ClientAuthStore::new(&cfg, &ListenersConfig::default());
        let now = current_unix_secs();

        let target_v4 = Ipv4Addr::from_str(
            &store.compute_ipv4_target(Some("claude.ai"), now).unwrap(),
        )
        .unwrap();
        let octets = target_v4.octets();
        assert_eq!((octets[0], octets[1], octets[2]), (198, 51, 100));
        assert!((1..=254).contains(&octets[3]));

        // Before DNS whitelist: denied
        assert!(!store.is_authorized(
            IpAddr::V4(Ipv4Addr::new(100, 64, 10, 5)),
            IpAddr::V4(target_v4),
            443,
            Some("claude.ai"),
        ));

        // Whitelist from DNS for /24 CGNAT -> another IP in same /24 passes
        store
            .allow_client("100.64.10.5", Some("claude.ai"), 60)
            .unwrap();
        assert!(store.is_authorized(
            IpAddr::V4(Ipv4Addr::new(100, 64, 10, 99)),
            IpAddr::V4(target_v4),
            443,
            Some("claude.ai"),
        ));
        assert!(!store.is_authorized(
            IpAddr::V4(Ipv4Addr::new(100, 64, 10, 99)),
            IpAddr::V4(target_v4),
            443,
            Some("other.ai"),
        ));
    }
}
