use std::collections::HashSet;
use std::net::{IpAddr, SocketAddr};
use std::str::FromStr;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Duration;

use hickory_resolver::config::{
    ConnectionConfig, LookupIpStrategy, NameServerConfig, ResolveHosts, ResolverConfig,
    ResolverOpts, CLOUDFLARE, GOOGLE,
};
use hickory_resolver::net::runtime::TokioRuntimeProvider;
use hickory_resolver::{Resolver, TokioResolver};
use thiserror::Error;

use crate::config::{DnsResolverConfig, ResolverMode};

#[derive(Debug, Error)]
pub enum ResolveError {
    #[error("Invalid target address '{0}'")]
    InvalidTarget(String),
    #[error("Failed initializing DNS resolver: {0}")]
    InitFailed(String),
    #[error("DNS resolution failed for '{host}': {reason}")]
    DnsFailed { host: String, reason: String },
    #[error("No allowed IP addresses returned for '{0}'")]
    NoAddresses(String),
}

pub struct EdgeResolver {
    inner: TokioResolver,
    rr_counter: AtomicUsize,
}

impl EdgeResolver {
    pub fn new(cfg: &DnsResolverConfig) -> Result<Self, ResolveError> {
        let mut opts = ResolverOpts::default();
        opts.timeout = Duration::from_secs(cfg.timeout_secs.clamp(1, 30));
        opts.attempts = 2;
        opts.cache_size = cfg.cache_size.clamp(128, 32_768) as u64;
        opts.ip_strategy = if cfg.ipv6 {
            LookupIpStrategy::Ipv4thenIpv6
        } else {
            LookupIpStrategy::Ipv4Only
        };
        opts.use_hosts_file = ResolveHosts::Never;

        let resolver_config = match cfg.mode {
            ResolverMode::CloudflareDot => ResolverConfig::tls(&CLOUDFLARE),
            ResolverMode::GoogleDot => ResolverConfig::tls(&GOOGLE),
            ResolverMode::CustomUdp => {
                let mut servers = Vec::new();
                for raw in &cfg.custom_servers {
                    if let Ok(addr) = parse_dns_socket_addr(raw) {
                        let mut udp = ConnectionConfig::udp();
                        udp.port = addr.port();
                        let mut tcp = ConnectionConfig::tcp();
                        tcp.port = addr.port();
                        servers.push(NameServerConfig::new(addr.ip(), true, vec![udp, tcp]));
                    }
                }
                if servers.is_empty() {
                    ResolverConfig::tls(&CLOUDFLARE)
                } else {
                    ResolverConfig::from_name_servers(servers)
                }
            }
        };

        let inner = Resolver::builder_with_config(resolver_config, TokioRuntimeProvider::default())
            .with_options(opts)
            .build()
            .map_err(|e| ResolveError::InitFailed(e.to_string()))?;

        Ok(Self {
            inner,
            rr_counter: AtomicUsize::new(0),
        })
    }

    /// Resolves either a literal IP:port (`1.2.3.4:443`, `[::1]:443`) or `host[:port]` via DoT.
    /// When `public_origin_only` is true (DynamicOrigin), rejects all non-public/internal IPs
    /// and any IP in `blocked_ips` to prevent SSRF and self-loop DoS.
    pub async fn resolve_target(
        &self,
        raw_target: &str,
        default_port: u16,
        public_origin_only: bool,
        blocked_ips: &HashSet<IpAddr>,
    ) -> Result<Vec<SocketAddr>, ResolveError> {
        let trimmed = raw_target.trim();
        if trimmed.is_empty() {
            return Err(ResolveError::InvalidTarget(raw_target.to_string()));
        }

        if let Ok(sa) = SocketAddr::from_str(trimmed) {
            return self.filter_addrs(vec![sa], raw_target, public_origin_only, blocked_ips);
        }

        if let Ok(ip) = IpAddr::from_str(trimmed) {
            return self.filter_addrs(
                vec![SocketAddr::new(ip, default_port)],
                raw_target,
                public_origin_only,
                blocked_ips,
            );
        }

        let (host, port) = split_host_port(trimmed, default_port)?;
        if let Ok(ip) = IpAddr::from_str(host) {
            return self.filter_addrs(
                vec![SocketAddr::new(ip, port)],
                host,
                public_origin_only,
                blocked_ips,
            );
        }

        let lookup = self
            .inner
            .lookup_ip(host)
            .await
            .map_err(|e| ResolveError::DnsFailed {
                host: host.to_string(),
                reason: e.to_string(),
            })?;

        let raw_addrs: Vec<SocketAddr> = lookup.iter().map(|ip| SocketAddr::new(ip, port)).collect();
        self.filter_addrs(raw_addrs, host, public_origin_only, blocked_ips)
    }

    fn filter_addrs(
        &self,
        addrs: Vec<SocketAddr>,
        target_label: &str,
        public_origin_only: bool,
        blocked_ips: &HashSet<IpAddr>,
    ) -> Result<Vec<SocketAddr>, ResolveError> {
        let mut filtered: Vec<SocketAddr> = if public_origin_only {
            addrs
                .into_iter()
                .filter(|sa| {
                    let canonical = sa.ip().to_canonical();
                    is_public_routable_ip(canonical) && !blocked_ips.contains(&canonical)
                })
                .collect()
        } else {
            addrs
        };

        if filtered.is_empty() {
            return Err(ResolveError::NoAddresses(target_label.to_string()));
        }

        if filtered.len() > 1 {
            // Preserve IPv4 priority while load-balancing within each address family
            // so Happy Eyeballs tries a fresh IPv4 endpoint first without randomly stalling on IPv6.
            let mut v4: Vec<SocketAddr> = filtered.iter().copied().filter(|a| a.is_ipv4()).collect();
            let mut v6: Vec<SocketAddr> = filtered.iter().copied().filter(|a| a.is_ipv6()).collect();
            let rot = self.rr_counter.fetch_add(1, Ordering::Relaxed);
            if v4.len() > 1 {
                let r4 = rot % v4.len();
                v4.rotate_left(r4);
            }
            if v6.len() > 1 {
                let r6 = rot % v6.len();
                v6.rotate_left(r6);
            }
            filtered.clear();
            let max_len = v4.len().max(v6.len());
            for i in 0..max_len {
                if let Some(&addr4) = v4.get(i) {
                    filtered.push(addr4);
                }
                if let Some(&addr6) = v6.get(i) {
                    filtered.push(addr6);
                }
            }
        }

        Ok(filtered)
    }
}

pub fn build_blocked_ip_set(raw_ips: &[String]) -> HashSet<IpAddr> {
    let mut set = HashSet::new();
    for raw in raw_ips {
        if let Ok(ip) = IpAddr::from_str(raw.trim().trim_matches(&['[', ']'][..])) {
            set.insert(ip.to_canonical());
        }
    }
    set
}

pub fn is_public_routable_ip(ip: IpAddr) -> bool {
    match ip.to_canonical() {
        IpAddr::V4(v4) => {
            let o = v4.octets();
            let is_cgnat = o[0] == 100 && (o[1] & 0b1100_0000) == 64; // 100.64.0.0/10
            let is_benchmark = o[0] == 198 && (o[1] == 18 || o[1] == 19); // 198.18.0.0/15
            !(v4.is_loopback()
                || v4.is_private()
                || v4.is_link_local()
                || v4.is_unspecified()
                || v4.is_multicast()
                || v4.is_broadcast()
                || v4.is_documentation()
                || is_cgnat
                || is_benchmark
                || o[0] == 0)
        }
        IpAddr::V6(v6) => {
            let segs = v6.segments();
            let is_ula = (segs[0] & 0xfe00) == 0xfc00; // fc00::/7
            let is_link_local = (segs[0] & 0xffc0) == 0xfe80; // fe80::/10
            let is_doc = segs[0] == 0x2001 && segs[1] == 0x0db8;
            !(v6.is_loopback()
                || v6.is_unspecified()
                || v6.is_multicast()
                || is_ula
                || is_link_local
                || is_doc)
        }
    }
}

pub fn split_host_port(input: &str, default_port: u16) -> Result<(&str, u16), ResolveError> {
    let trimmed = input.trim();
    if let Some(rest) = trimmed.strip_prefix('[') {
        if let Some(end) = rest.find(']') {
            let host = &rest[..end];
            let after = &rest[end + 1..];
            if after.is_empty() {
                return Ok((host, default_port));
            }
            if let Some(port_str) = after.strip_prefix(':') {
                let port = port_str
                    .parse::<u16>()
                    .map_err(|_| ResolveError::InvalidTarget(input.to_string()))?;
                return Ok((host, port));
            }
        }
        return Err(ResolveError::InvalidTarget(input.to_string()));
    }

    if let Some((host, port_str)) = trimmed.rsplit_once(':')
        && !host.contains(':')
    {
        let port = port_str
            .parse::<u16>()
            .map_err(|_| ResolveError::InvalidTarget(input.to_string()))?;
        return Ok((host.trim(), port));
    }

    Ok((trimmed, default_port))
}

fn parse_dns_socket_addr(raw: &str) -> Result<SocketAddr, ResolveError> {
    let trimmed = raw.trim();
    if let Ok(sa) = SocketAddr::from_str(trimmed) {
        return Ok(sa);
    }
    if let Ok(ip) = IpAddr::from_str(trimmed) {
        return Ok(SocketAddr::new(ip, 53));
    }
    Err(ResolveError::InvalidTarget(raw.to_string()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn blocks_ssrf_and_self_ips_on_dynamic_origin() {
        assert!(!is_public_routable_ip(IpAddr::from_str("127.0.0.1").unwrap()));
        assert!(!is_public_routable_ip(IpAddr::from_str("169.254.169.254").unwrap()));
        assert!(!is_public_routable_ip(IpAddr::from_str("172.17.0.2").unwrap()));
        assert!(!is_public_routable_ip(IpAddr::from_str("100.64.0.1").unwrap()));
        assert!(!is_public_routable_ip(IpAddr::from_str("fc00::1").unwrap()));
        assert!(!is_public_routable_ip(IpAddr::from_str("fe80::1").unwrap()));
        assert!(!is_public_routable_ip(IpAddr::from_str("::ffff:127.0.0.1").unwrap()));
        assert!(is_public_routable_ip(IpAddr::from_str("1.1.1.1").unwrap()));
        assert!(is_public_routable_ip(IpAddr::from_str("2a12:bec4:1bb0:dfc::2").unwrap()));
    }
}
