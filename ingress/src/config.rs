use std::collections::{HashMap, HashSet};
use std::net::IpAddr;
use std::sync::Arc;

use regex::{RegexBuilder, RegexSet, RegexSetBuilder};
use serde::{Deserialize, Serialize};
use thiserror::Error;

#[derive(Debug, Error)]
pub enum ConfigError {
    #[error("Invalid JSON config: {0}")]
    InvalidJson(#[from] serde_json::Error),
    #[error("Invalid regex pattern '{pattern}': {source}")]
    InvalidRegex {
        pattern: String,
        #[source]
        source: regex::Error,
    },
    #[error("Invalid socket address '{0}'")]
    InvalidAddress(String),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum EdgeProtocol {
    Http,
    Tls,
    Quic,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum RouteTargetMode {
    #[default]
    Direct,
    Terminate,
    Socks5,
    Kestrel,
    Drop,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum TlsAlgorithm {
    #[default]
    EcdsaP256,
    EcdsaP384,
    #[serde(rename = "rsa_2048", alias = "rsa2048")]
    Rsa2048,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum MinTlsVersion {
    #[default]
    Tls12,
    Tls13,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum BrowserProfile {
    #[default]
    Default,
    Chrome,
    Firefox,
    Safari,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct MitmConfig {
    pub enabled: bool,
    pub leaf_key_algorithm: TlsAlgorithm,
    pub min_tls_version: MinTlsVersion,
    pub enable_post_quantum_kex: bool,
    pub egress_browser_profile: BrowserProfile,
    pub leaf_ttl_days: u32,
    pub leaf_cache_capacity: usize,
    pub mirror_domain_suffix: Option<String>,
    pub ca_cert_pem: Option<String>,
    pub ca_key_pem: Option<String>,
    pub ech_enabled: bool,
    pub ech_config_base64: Option<String>,
    pub ech_config_list_base64: Option<String>,
    pub ech_private_key_base64: Option<String>,
    pub ech_previous_config_base64: Option<String>,
    pub ech_previous_private_key_base64: Option<String>,
    pub ech_public_name: Option<String>,
    pub ech_client_enabled: bool,
    pub ech_fallback_address: Option<String>,
}

impl Default for MitmConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            leaf_key_algorithm: TlsAlgorithm::EcdsaP256,
            min_tls_version: MinTlsVersion::Tls12,
            enable_post_quantum_kex: true,
            egress_browser_profile: BrowserProfile::Default,
            leaf_ttl_days: 14,
            leaf_cache_capacity: 4096,
            mirror_domain_suffix: None,
            ca_cert_pem: None,
            ca_key_pem: None,
            ech_enabled: false,
            ech_config_base64: None,
            ech_config_list_base64: None,
            ech_private_key_base64: None,
            ech_previous_config_base64: None,
            ech_previous_private_key_base64: None,
            ech_public_name: None,
            ech_client_enabled: false,
            ech_fallback_address: None,
        }
    }
}

pub fn default_schema_version() -> u32 {
    2
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ProxyProtocolMode {
    #[default]
    None,
    V1,
    V2,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum EmptySniAction {
    Drop,
    #[default]
    Kestrel,
    Upstream,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum DefaultRoutePolicy {
    Drop,
    DynamicSni,
    #[default]
    Kestrel,
    Upstream,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum TunnelProtocol {
    Tcp,
    Udp,
    Both,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ResolverMode {
    #[default]
    CloudflareDot,
    GoogleDot,
    CustomUdp,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct ListenersConfig {
    pub http_listen: Option<String>,
    pub tls_listen: Option<String>,
    pub quic_listen: Option<String>,
    pub alt_tls_listen: Option<String>,
    pub alt_quic_listen: Option<String>,
    pub kestrel_http: String,
    pub kestrel_https: String,
    pub kestrel_proxy_protocol: ProxyProtocolMode,
}

impl Default for ListenersConfig {
    fn default() -> Self {
        Self {
            http_listen: Some("[::]:80".to_string()),
            tls_listen: Some("[::]:443".to_string()),
            quic_listen: Some("[::]:443".to_string()),
            alt_tls_listen: None,
            alt_quic_listen: None,
            kestrel_http: "127.0.0.1:5080".to_string(),
            kestrel_https: "127.0.0.1:5443".to_string(),
            kestrel_proxy_protocol: ProxyProtocolMode::None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct AuthConfig {
    pub ipv4_subnet: Option<String>,
    pub ipv4_hmac_auth: bool,
    pub ipv6_hmac_prefix: Option<String>,
    pub ipv6_iid_top_fixed_bits: u8,
    pub ipv6_iid_top_fixed_value: String,
    pub ipv6_iid_bottom_fixed_bits: u8,
    pub ipv6_iid_bottom_fixed_value: String,
    pub ipv6_hmac_secret: Option<String>,
    pub ipv6_window_secs: u64,
    pub ipv4_cgnat_prefix_len: u8,
    pub sliding_extend_secs: u64,
    pub max_allowed_entries: usize,
    pub alt_port_grants_auth: bool,
}

impl Default for AuthConfig {
    fn default() -> Self {
        Self {
            ipv4_subnet: None,
            ipv4_hmac_auth: false,
            ipv6_hmac_prefix: None,
            ipv6_iid_top_fixed_bits: 8,
            ipv6_iid_top_fixed_value: "67".to_string(),
            ipv6_iid_bottom_fixed_bits: 8,
            ipv6_iid_bottom_fixed_value: "67".to_string(),
            ipv6_hmac_secret: None,
            ipv6_window_secs: 3600,
            ipv4_cgnat_prefix_len: 32,
            sliding_extend_secs: 300,
            max_allowed_entries: 65_536,
            alt_port_grants_auth: false,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct SniRouteConfig {
    pub id: String,
    pub name: String,
    pub enabled: bool,
    pub pattern: String,
    pub domain_list_id: Option<String>,
    pub protocols: Vec<EdgeProtocol>,
    pub target: Option<String>,
    pub mode: RouteTargetMode,
    pub proxy_protocol: ProxyProtocolMode,
    pub outbound_bind: Option<String>,
    pub connect_timeout_secs: u64,
    pub idle_timeout_secs: u64,
    pub require_auth: bool,
}

impl Default for SniRouteConfig {
    fn default() -> Self {
        Self {
            id: String::new(),
            name: String::new(),
            enabled: true,
            pattern: String::new(),
            domain_list_id: None,
            protocols: Vec::new(),
            target: None,
            mode: RouteTargetMode::Direct,
            proxy_protocol: ProxyProtocolMode::None,
            outbound_bind: None,
            connect_timeout_secs: 5,
            idle_timeout_secs: 3600,
            require_auth: false,
        }
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub struct DomainListRulesConfig {
    pub exact: Vec<String>,
    pub suffixes: Vec<String>,
    pub exc_exact: Vec<String>,
    pub exc_suffixes: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct RawTunnelConfig {
    pub id: String,
    pub name: String,
    pub enabled: bool,
    pub protocol: TunnelProtocol,
    pub listen: String,
    pub target: String,
    pub outbound_bind: Option<String>,
    pub proxy_protocol: ProxyProtocolMode,
    pub connect_timeout_secs: u64,
    pub idle_timeout_secs: u64,
    pub tcp_nodelay: bool,
    pub tcp_keepalive: bool,
}

impl Default for RawTunnelConfig {
    fn default() -> Self {
        Self {
            id: String::new(),
            name: String::new(),
            enabled: true,
            protocol: TunnelProtocol::Both,
            listen: "0.0.0.0:9339".to_string(),
            target: String::new(),
            outbound_bind: None,
            proxy_protocol: ProxyProtocolMode::None,
            connect_timeout_secs: 5,
            idle_timeout_secs: 3600,
            tcp_nodelay: true,
            tcp_keepalive: true,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct DnsResolverConfig {
    pub mode: ResolverMode,
    pub custom_servers: Vec<String>,
    pub ipv6: bool,
    pub timeout_secs: u64,
    pub cache_size: usize,
}

impl Default for DnsResolverConfig {
    fn default() -> Self {
        Self {
            mode: ResolverMode::CloudflareDot,
            custom_servers: Vec::new(),
            ipv6: true,
            timeout_secs: 5,
            cache_size: 4096,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct LimitsConfig {
    pub handshake_timeout_ms: u64,
    pub quic_initial_buffer_cap: usize,
    pub udp_idle_timeout_secs: u64,
    pub max_tcp_conns: usize,
    pub max_udp_sessions: usize,
    pub max_pending_quic_dcids: usize,
}

impl Default for LimitsConfig {
    fn default() -> Self {
        Self {
            handshake_timeout_ms: 3000,
            quic_initial_buffer_cap: 16 * 1024,
            udp_idle_timeout_secs: 120,
            max_tcp_conns: 16_384,
            max_udp_sessions: 32_768,
            max_pending_quic_dcids: 4096,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct EdgeConfig {
    #[serde(default = "default_schema_version")]
    pub schema_version: u32,
    pub log_level: String,
    pub listeners: ListenersConfig,
    pub auth: AuthConfig,
    pub mitm: MitmConfig,
    pub default_dynamic_require_auth: bool,
    pub sni_routes: Vec<SniRouteConfig>,
    pub domain_lists: HashMap<String, DomainListRulesConfig>,
    pub proxy_rules: Vec<crate::rules::ProxyRuleConfig>,
    pub js_assets: Vec<crate::rules::ProxyJsAssetConfig>,
    pub roto_scripts: Vec<crate::rules::RotoScriptConfig>,
    pub empty_sni_action: EmptySniAction,
    pub empty_sni_target: Option<String>,
    pub default_policy: DefaultRoutePolicy,
    pub default_target: Option<String>,
    pub blocked_origin_ips: Vec<String>,
    pub raw_forwards: Vec<RawTunnelConfig>,
    pub dns_resolver: DnsResolverConfig,
    pub limits: LimitsConfig,
}

impl Default for EdgeConfig {
    fn default() -> Self {
        Self {
            schema_version: default_schema_version(),
            log_level: "info".to_string(),
            listeners: ListenersConfig::default(),
            auth: AuthConfig::default(),
            mitm: MitmConfig::default(),
            default_dynamic_require_auth: true,
            sni_routes: Vec::new(),
            domain_lists: HashMap::new(),
            proxy_rules: Vec::new(),
            js_assets: Vec::new(),
            roto_scripts: Vec::new(),
            empty_sni_action: EmptySniAction::Kestrel,
            empty_sni_target: None,
            default_policy: DefaultRoutePolicy::Kestrel,
            default_target: None,
            blocked_origin_ips: Vec::new(),
            raw_forwards: Vec::new(),
            dns_resolver: DnsResolverConfig::default(),
            limits: LimitsConfig::default(),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum RouteDecision {
    Kestrel,
    Drop,
    Terminate {
        rule_name: String,
        target: Option<String>,
        host: String,
        port: u16,
        outbound_bind: Option<String>,
        connect_timeout_secs: u64,
        idle_timeout_secs: u64,
        require_auth: bool,
    },
    Upstream {
        rule_name: String,
        target: String,
        mode: RouteTargetMode,
        proxy_protocol: ProxyProtocolMode,
        outbound_bind: Option<String>,
        connect_timeout_secs: u64,
        idle_timeout_secs: u64,
        require_auth: bool,
    },
    DynamicOrigin {
        rule_name: String,
        host: String,
        port: u16,
        proxy_protocol: ProxyProtocolMode,
        outbound_bind: Option<String>,
        connect_timeout_secs: u64,
        idle_timeout_secs: u64,
        require_auth: bool,
    },
}

#[derive(Debug, Default)]
struct CompiledDomainList {
    exact: HashSet<String>,
    suffixes: HashSet<String>,
    exc_exact: HashSet<String>,
    exc_suffixes: HashSet<String>,
}

impl CompiledDomainList {
    fn from_config(cfg: &DomainListRulesConfig) -> Self {
        let norm_set = |items: &[String]| -> HashSet<String> {
            items
                .iter()
                .map(|s| s.trim().trim_matches('.').to_ascii_lowercase())
                .filter(|s| !s.is_empty())
                .collect()
        };

        Self {
            exact: norm_set(&cfg.exact),
            suffixes: norm_set(&cfg.suffixes),
            exc_exact: norm_set(&cfg.exc_exact),
            exc_suffixes: norm_set(&cfg.exc_suffixes),
        }
    }

    fn matches(&self, domain_lower: &str) -> bool {
        if domain_lower.is_empty() {
            return false;
        }

        if self.exc_exact.contains(domain_lower) {
            return false;
        }

        if !self.exc_suffixes.is_empty() {
            let mut cursor = domain_lower;
            loop {
                if self.exc_suffixes.contains(cursor) {
                    return false;
                }
                match cursor.find('.') {
                    Some(idx) => cursor = &cursor[idx + 1..],
                    None => break,
                }
            }
        }

        if self.exact.contains(domain_lower) {
            return true;
        }

        if !self.suffixes.is_empty() {
            let mut cursor = domain_lower;
            loop {
                if self.suffixes.contains(cursor) {
                    return true;
                }
                match cursor.find('.') {
                    Some(idx) => cursor = &cursor[idx + 1..],
                    None => break,
                }
            }
        }

        false
    }
}

#[derive(Debug)]
pub struct CompiledSniRule {
    pub config: SniRouteConfig,
    regex_index: Option<usize>,
    domain_list_id: Option<String>,
}

#[derive(Debug)]
pub struct RouterTable {
    pub config: Arc<EdgeConfig>,
    pub blocked_origin_ips: Arc<HashSet<IpAddr>>,
    regex_set: RegexSet,
    domain_lists: HashMap<String, CompiledDomainList>,
    rules: Vec<CompiledSniRule>,
}

impl RouterTable {
    pub fn compile(config: EdgeConfig) -> Result<Self, ConfigError> {
        let mut active_rules = Vec::new();
        let mut patterns = Vec::new();

        for r in &config.sni_routes {
            if !r.enabled {
                continue;
            }

            let list_id = r
                .domain_list_id
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(str::to_string);

            if let Some(id) = list_id {
                active_rules.push(CompiledSniRule {
                    config: r.clone(),
                    regex_index: None,
                    domain_list_id: Some(id),
                });
            } else if !r.pattern.trim().is_empty() {
                let normalized = normalize_rule_pattern(&r.pattern);
                if let Err(err) = RegexBuilder::new(&normalized).case_insensitive(true).build() {
                    return Err(ConfigError::InvalidRegex {
                        pattern: normalized,
                        source: err,
                    });
                }
                let idx = patterns.len();
                patterns.push(normalized);
                active_rules.push(CompiledSniRule {
                    config: r.clone(),
                    regex_index: Some(idx),
                    domain_list_id: None,
                });
            }
        }

        let regex_set = RegexSetBuilder::new(&patterns)
            .case_insensitive(true)
            .build()
            .map_err(|err| ConfigError::InvalidRegex {
                pattern: patterns.join("|"),
                source: err,
            })?;

        let domain_lists = config
            .domain_lists
            .iter()
            .map(|(k, v)| (k.clone(), CompiledDomainList::from_config(v)))
            .collect();

        let blocked_origin_ips = Arc::new(crate::resolver::build_blocked_ip_set(
            &config.blocked_origin_ips,
        ));

        Ok(Self {
            config: Arc::new(config),
            blocked_origin_ips,
            regex_set,
            domain_lists,
            rules: active_rules,
        })
    }

    pub fn resolve(
        &self,
        protocol: EdgeProtocol,
        server_name: Option<&str>,
        is_acme_http_challenge: bool,
    ) -> RouteDecision {
        if protocol == EdgeProtocol::Http && is_acme_http_challenge {
            return RouteDecision::Kestrel;
        }

        let default_port = match protocol {
            EdgeProtocol::Http => 80,
            EdgeProtocol::Tls | EdgeProtocol::Quic => 443,
        };

        let trimmed_sni = server_name
            .map(|s| s.trim().trim_end_matches('.'))
            .filter(|s| !s.is_empty());

        let Some(sni) = trimmed_sni else {
            return match self.config.empty_sni_action {
                EmptySniAction::Drop => RouteDecision::Drop,
                EmptySniAction::Kestrel => RouteDecision::Kestrel,
                EmptySniAction::Upstream => match self
                    .config
                    .empty_sni_target
                    .as_deref()
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
                {
                    Some(addr) => RouteDecision::Upstream {
                        rule_name: "empty_sni".to_string(),
                        target: addr.to_string(),
                        mode: RouteTargetMode::Direct,
                        proxy_protocol: ProxyProtocolMode::None,
                        outbound_bind: None,
                        connect_timeout_secs: 5,
                        idle_timeout_secs: 3600,
                        require_auth: false,
                    },
                    None => RouteDecision::Drop,
                },
            };
        };

        let regex_matches = self.regex_set.matches(sni);
        let sni_lower = if self.domain_lists.is_empty() {
            String::new()
        } else {
            sni.to_ascii_lowercase()
        };

        for rule in &self.rules {
            if !rule.config.protocols.is_empty() && !rule.config.protocols.contains(&protocol) {
                continue;
            }

            let matched = if let Some(ref list_id) = rule.domain_list_id {
                self.domain_lists
                    .get(list_id)
                    .is_some_and(|dl| dl.matches(&sni_lower))
            } else if let Some(idx) = rule.regex_index {
                regex_matches.matched(idx)
            } else {
                false
            };

            if matched {
                return self.decision_from_rule(&rule.config, sni, default_port);
            }
        }

        match self.config.default_policy {
            DefaultRoutePolicy::DynamicSni => RouteDecision::DynamicOrigin {
                rule_name: "default_dynamic".to_string(),
                host: sni.to_string(),
                port: default_port,
                proxy_protocol: ProxyProtocolMode::None,
                outbound_bind: None,
                connect_timeout_secs: 5,
                idle_timeout_secs: 3600,
                require_auth: self.config.default_dynamic_require_auth,
            },
            DefaultRoutePolicy::Kestrel => RouteDecision::Kestrel,
            DefaultRoutePolicy::Drop => RouteDecision::Drop,
            DefaultRoutePolicy::Upstream => match self
                .config
                .default_target
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
            {
                Some(addr) => RouteDecision::Upstream {
                    rule_name: "default_upstream".to_string(),
                    target: addr.to_string(),
                    mode: RouteTargetMode::Direct,
                    proxy_protocol: ProxyProtocolMode::None,
                    outbound_bind: None,
                    connect_timeout_secs: 5,
                    idle_timeout_secs: 3600,
                    require_auth: false,
                },
                None => RouteDecision::Drop,
            },
        }
    }

    fn decision_from_rule(
        &self,
        rule: &SniRouteConfig,
        sni: &str,
        default_port: u16,
    ) -> RouteDecision {
        let rule_name = if rule.name.is_empty() {
            rule.pattern.clone()
        } else {
            rule.name.clone()
        };

        match rule.mode {
            RouteTargetMode::Drop => RouteDecision::Drop,
            RouteTargetMode::Kestrel => RouteDecision::Kestrel,
            RouteTargetMode::Terminate => {
                let target_opt = rule
                    .target
                    .as_deref()
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
                    .map(str::to_string);
                RouteDecision::Terminate {
                    rule_name,
                    target: target_opt,
                    host: sni.to_string(),
                    port: default_port,
                    outbound_bind: rule.outbound_bind.clone(),
                    connect_timeout_secs: rule.connect_timeout_secs.max(1),
                    idle_timeout_secs: rule.idle_timeout_secs.max(5),
                    require_auth: rule.require_auth,
                }
            }
            RouteTargetMode::Socks5 | RouteTargetMode::Direct => {
                let target_opt = rule
                    .target
                    .as_deref()
                    .map(str::trim)
                    .filter(|s| !s.is_empty());

                match target_opt {
                    Some(target) => RouteDecision::Upstream {
                        rule_name,
                        target: target.to_string(),
                        mode: rule.mode,
                        proxy_protocol: rule.proxy_protocol,
                        outbound_bind: rule.outbound_bind.clone(),
                        connect_timeout_secs: rule.connect_timeout_secs.max(1),
                        idle_timeout_secs: rule.idle_timeout_secs.max(5),
                        require_auth: rule.require_auth,
                    },
                    None => RouteDecision::DynamicOrigin {
                        rule_name,
                        host: sni.to_string(),
                        port: default_port,
                        proxy_protocol: rule.proxy_protocol,
                        outbound_bind: rule.outbound_bind.clone(),
                        connect_timeout_secs: rule.connect_timeout_secs.max(1),
                        idle_timeout_secs: rule.idle_timeout_secs.max(5),
                        require_auth: rule.require_auth,
                    },
                }
            }
        }
    }
}

/// Supports regex directly, while also converting nginx-style `.domain.tld` or `*.domain.tld`
/// shorthands (when no regex metacharacters other than `.` and leading `*` are present)
/// into safe suffix regexes if desired, or keeps valid regex intact.
pub fn normalize_rule_pattern(raw: &str) -> String {
    let trimmed = raw.trim();
    if let Some(rest) = trimmed.strip_prefix("*.") {
        if !rest.contains(['^', '$', '[', ']', '(', ')', '+', '?', '{', '}', '|', '\\']) {
            return format!(r"(^|\.){}$", regex::escape(rest));
        }
    }
    if let Some(rest) = trimmed.strip_prefix('.') {
        if !rest.contains(['^', '$', '[', ']', '(', ')', '*', '+', '?', '{', '}', '|', '\\']) {
            return format!(r"(^|\.){}$", regex::escape(rest));
        }
    }
    trimmed.to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn router_matches_nginx_style_and_falls_back_to_dynamic_sni() {
        let mut cfg = EdgeConfig::default();
        cfg.default_policy = DefaultRoutePolicy::DynamicSni;
        cfg.sni_routes = vec![
            SniRouteConfig {
                id: "1".into(),
                name: "Personal".into(),
                enabled: true,
                pattern: ".tranny.eu.cc".into(),
                target: Some("[2a12:bec4:1bb0:dfc::2]:443".into()),
                ..Default::default()
            },
            SniRouteConfig {
                id: "2".into(),
                name: "Tor Onion".into(),
                enabled: true,
                pattern: r"\.onion$".into(),
                target: Some("127.0.0.1:9050".into()),
                mode: RouteTargetMode::Socks5,
                ..Default::default()
            },
            SniRouteConfig {
                id: "3".into(),
                name: "Admin".into(),
                enabled: true,
                pattern: r"^admin\.kursovaya\.cv$".into(),
                mode: RouteTargetMode::Kestrel,
                ..Default::default()
            },
        ];

        let table = RouterTable::compile(cfg).unwrap();

        match table.resolve(EdgeProtocol::Tls, Some("dns.tranny.eu.cc"), false) {
            RouteDecision::Upstream { target, .. } => {
                assert_eq!(target, "[2a12:bec4:1bb0:dfc::2]:443");
            }
            other => panic!("Unexpected route: {other:?}"),
        }

        match table.resolve(EdgeProtocol::Tls, Some("duckduckgo.onion"), false) {
            RouteDecision::Upstream { target, mode, .. } => {
                assert_eq!(target, "127.0.0.1:9050");
                assert_eq!(mode, RouteTargetMode::Socks5);
            }
            other => panic!("Unexpected route: {other:?}"),
        }

        assert_eq!(
            table.resolve(EdgeProtocol::Tls, Some("admin.kursovaya.cv"), false),
            RouteDecision::Kestrel
        );

        match table.resolve(EdgeProtocol::Tls, Some("chatgpt.com"), false) {
            RouteDecision::DynamicOrigin { host, port, .. } => {
                assert_eq!(host, "chatgpt.com");
                assert_eq!(port, 443);
            }
            other => panic!("Unexpected route: {other:?}"),
        }

        assert_eq!(
            table.resolve(EdgeProtocol::Tls, None, false),
            RouteDecision::Kestrel
        );
        assert_eq!(
            table.resolve(EdgeProtocol::Http, Some("chatgpt.com"), true),
            RouteDecision::Kestrel
        );

        let default_table = RouterTable::compile(EdgeConfig::default()).unwrap();
        assert_eq!(
            default_table.resolve(EdgeProtocol::Tls, Some("unknown.example"), false),
            RouteDecision::Kestrel
        );
    }

    #[test]
    fn router_matches_virtual_domain_lists_and_exceptions() {
        let mut cfg = EdgeConfig::default();
        cfg.default_policy = DefaultRoutePolicy::Drop;
        cfg.domain_lists.insert(
            "list-1".into(),
            DomainListRulesConfig {
                exact: vec!["exact-only.net".into()],
                suffixes: vec!["youtube.com".into(), "googlevideo.com".into()],
                exc_exact: vec!["music.youtube.com".into()],
                exc_suffixes: vec!["studio.youtube.com".into()],
            },
        );
        cfg.sni_routes = vec![SniRouteConfig {
            id: "r1".into(),
            name: "Video via List".into(),
            enabled: true,
            domain_list_id: Some("list-1".into()),
            mode: RouteTargetMode::Socks5,
            target: Some("127.0.0.1:9050".into()),
            ..Default::default()
        }];

        let table = RouterTable::compile(cfg).unwrap();

        assert!(matches!(
            table.resolve(EdgeProtocol::Tls, Some("www.YouTube.com."), false),
            RouteDecision::Upstream { target, .. } if target == "127.0.0.1:9050"
        ));
        assert!(matches!(
            table.resolve(EdgeProtocol::Tls, Some("exact-only.net"), false),
            RouteDecision::Upstream { .. }
        ));
        assert_eq!(
            table.resolve(EdgeProtocol::Tls, Some("sub.exact-only.net"), false),
            RouteDecision::Drop
        );
        assert_eq!(
            table.resolve(EdgeProtocol::Tls, Some("music.youtube.com"), false),
            RouteDecision::Drop
        );
        assert_eq!(
            table.resolve(EdgeProtocol::Tls, Some("a.studio.youtube.com"), false),
            RouteDecision::Drop
        );
    }
}
