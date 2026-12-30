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
            LookupIpStrategy::Ipv4AndIpv6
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

    /// Discover the origin's public ECH keys through the configured resolver.
    /// Never reuse our own inbound ECHConfigList for a different endpoint.
    pub async fn ech_config(&self, host: &str, port: u16) -> Result<Option<Vec<u8>>, String> {
        use hickory_resolver::proto::rr::{RData, RecordType, rdata::svcb::SvcParamValue};
        if host.parse::<IpAddr>().is_ok() {
            return Ok(None);
        }
        let host = host.trim_end_matches('.');
        let mut name = if port == 443 {
            format!("{host}.")
        } else {
            format!("_{port}._https.{host}.")
        };
        for _ in 0..5 {
            let lookup = match self.inner.lookup(name.as_str(), RecordType::HTTPS).await {
                Ok(records) => records,
                Err(hickory_resolver::net::NetError::Dns(hickory_resolver::net::DnsError::NoRecordsFound(info)))
                    if matches!(info.response_code, hickory_resolver::proto::op::ResponseCode::NoError
                        | hickory_resolver::proto::op::ResponseCode::NXDomain) => return Ok(None),
                Err(err) => return Err(format!("ECH HTTPS lookup failed for {name}: {err}")),
            };
            let mut records: Vec<_> = lookup.answers().iter().filter_map(|record| match &record.data {
                RData::HTTPS(https) => Some(https),
                _ => None,
            }).collect();
            records.sort_by_key(|r| r.svc_priority);
            let Some(first) = records.first() else { return Ok(None) };
            if first.svc_priority == 0 {
                if first.target_name.is_root() {
                    return Ok(None);
                }
                name = first.target_name.to_string();
                continue;
            }
            for record in records {
                for (_, param) in &record.svc_params {
                    if let SvcParamValue::EchConfigList(list) = param {
                        if list.0.len() < 3 || usize::from(u16::from_be_bytes([list.0[0], list.0[1]])) != list.0.len() - 2 {
                            return Err(format!("Malformed HTTPS ECHConfigList for {name}"));
                        }
                        return Ok(Some(list.0.clone()));
                    }
                }
            }
            return Ok(None);
        }
        Err("Too many HTTPS aliases during ECH discovery".into())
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

#[cfg(test)]
pub(crate) async fn ech_test_server(name: String, config_list: Vec<u8>) -> (EdgeResolver, tokio::task::JoinHandle<()>) {
    let dns = tokio::net::UdpSocket::bind("127.0.0.1:0").await.unwrap();
    let resolver = EdgeResolver::new(&DnsResolverConfig {
        mode: ResolverMode::CustomUdp,
        custom_servers: vec![dns.local_addr().unwrap().to_string()],
        ..Default::default()
    }).unwrap();
    let dns_task = tokio::spawn(async move {
        let mut buf = [0u8; 2048];
        let (n, peer) = dns.recv_from(&mut buf).await.unwrap();
        let mut question = Vec::new();
        for label in name.split('.') {
            question.push(label.len() as u8);
            question.extend_from_slice(label.as_bytes());
        }
        question.extend_from_slice(&[0, 0, 65, 0, 1]);
        assert!(buf[..n].get(12..12 + question.len()).unwrap().eq_ignore_ascii_case(&question));
        let mut reply = buf[..2].to_vec();
        reply.extend_from_slice(&[0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0]);
        reply.extend_from_slice(&buf[12..12 + question.len()]);
        reply.extend_from_slice(&[0xc0, 12, 0, 65, 0, 1, 0, 0, 0, 60]);
        let mut rdata = vec![0, 1, 0];
        if !config_list.is_empty() {
            rdata.extend_from_slice(&[0, 5]);
            rdata.extend_from_slice(&(config_list.len() as u16).to_be_bytes());
            rdata.extend_from_slice(&config_list);
        }
        reply.extend_from_slice(&(rdata.len() as u16).to_be_bytes());
        reply.extend_from_slice(&rdata);
        dns.send_to(&reply, peer).await.unwrap();
    });

    (resolver, dns_task)
}

#[cfg(test)]
#[tokio::test]
async fn ech_discovery_distinguishes_absent_and_malformed_configs() {
    let (resolver, task) = ech_test_server("no-ech.test".into(), vec![]).await;
    assert_eq!(resolver.ech_config("no-ech.test", 443).await.unwrap(), None);
    task.await.unwrap();

    let (resolver, task) = ech_test_server("invalid.test".into(), vec![0, 5, 1, 2]).await;
    assert!(resolver.ech_config("invalid.test", 443).await.is_err());
    task.await.unwrap();
}
