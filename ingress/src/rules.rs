use std::collections::HashMap;
use std::sync::Arc;

use regex::Regex;
use serde::{Deserialize, Serialize};
use tracing::warn;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ProxyRuleAction {
    Block,
    Redirect,
    #[default]
    Modify,
    InjectJs,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum InjectPosition {
    #[default]
    HeadStart,
    HeadEnd,
    BodyStart,
    BodyEnd,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub struct ProxyRuleConfig {
    pub id: String,
    pub name: String,
    pub enabled: bool,
    pub priority: i32,
    pub host_pattern: String,
    pub path_pattern: Option<String>,
    pub action: ProxyRuleAction,
    pub block_status: Option<u16>,
    pub block_body: Option<String>,
    pub redirect_url: Option<String>,
    pub redirect_status: Option<u16>,
    pub rewrite_path_from: Option<String>,
    pub rewrite_path_to: Option<String>,
    pub set_request_headers: Option<HashMap<String, String>>,
    pub remove_request_headers: Option<Vec<String>>,
    pub set_response_headers: Option<HashMap<String, String>>,
    pub remove_response_headers: Option<Vec<String>>,
    pub inject_js_slugs: Option<Vec<String>>,
    pub inject_position: Option<InjectPosition>,
    pub strip_csp: bool,
    pub replace_body_find: Option<String>,
    pub replace_body_with: Option<String>,
    pub replace_body_enabled: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub struct ProxyJsAssetConfig {
    pub id: String,
    pub slug: String,
    pub name: String,
    pub enabled: bool,
    pub content: String,
    pub content_type: Option<String>,
    pub cache_control: Option<String>,
    pub inline: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub struct RotoScriptConfig {
    pub id: String,
    pub name: String,
    pub enabled: bool,
    pub priority: i32,
    pub host_pattern: String,
    pub path_pattern: Option<String>,
    pub source: String,
}

#[derive(Debug, Clone)]
pub struct CompiledProxyRule {
    pub cfg: ProxyRuleConfig,
    pub host_regex: Regex,
    pub path_regex: Option<Regex>,
}

#[derive(Debug, Clone, Default)]
pub struct CompiledRulesEngine {
    pub rules: Vec<Arc<CompiledProxyRule>>,
    pub js_assets: HashMap<String, Arc<ProxyJsAssetConfig>>,
}

impl CompiledRulesEngine {
    pub fn compile(rules: &[ProxyRuleConfig], assets: &[ProxyJsAssetConfig]) -> Self {
        let mut sorted: Vec<&ProxyRuleConfig> = rules.iter().filter(|r| r.enabled).collect();
        sorted.sort_by_key(|r| (r.priority, r.name.as_str()));

        let mut compiled = Vec::with_capacity(sorted.len());
        for rule in sorted {
            let pat = rule.host_pattern.trim();
            if pat.is_empty() {
                continue;
            }
            let host_regex = match Regex::new(pat) {
                Ok(re) => re,
                Err(err) => {
                    warn!(rule = %rule.name, pattern = %pat, error = %err, "Skipping proxy rule with invalid host regex");
                    continue;
                }
            };
            let path_regex = rule
                .path_pattern
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .and_then(|p| match Regex::new(p) {
                    Ok(re) => Some(re),
                    Err(err) => {
                        warn!(rule = %rule.name, pattern = %p, error = %err, "Ignoring invalid path regex on proxy rule");
                        None
                    }
                });
            compiled.push(Arc::new(CompiledProxyRule {
                cfg: rule.clone(),
                host_regex,
                path_regex,
            }));
        }

        let mut js_map = HashMap::new();
        for asset in assets.iter().filter(|a| a.enabled) {
            let slug = asset.slug.trim().to_ascii_lowercase();
            if !slug.is_empty() {
                js_map.insert(slug, Arc::new(asset.clone()));
            }
        }

        Self {
            rules: compiled,
            js_assets: js_map,
        }
    }

    pub fn match_rules(&self, host: &str, path: &str) -> Vec<Arc<CompiledProxyRule>> {
        let h = host.trim().to_ascii_lowercase();
        self.rules
            .iter()
            .filter(|r| {
                r.host_regex.is_match(&h)
                    && r.path_regex
                        .as_ref()
                        .map(|p| p.is_match(path))
                        .unwrap_or(true)
            })
            .cloned()
            .collect()
    }

    /// Resolve a virtual JS asset request from either:
    /// - `https://<slug>.internal-proxy/...`
    /// - `/__mendako/js/<slug>.js` on any terminated host
    pub fn resolve_js_asset(&self, host: &str, path: &str) -> Option<Arc<ProxyJsAssetConfig>> {
        let h = host.trim().to_ascii_lowercase();
        if let Some(sub) = h.strip_suffix(".internal-proxy") {
            let slug = sub.split('.').next().unwrap_or(sub).trim();
            if let Some(asset) = self.js_assets.get(slug) {
                return Some(Arc::clone(asset));
            }
        }
        if let Some(rest) = path.strip_prefix("/__mendako/js/") {
            let raw = rest.split('?').next().unwrap_or(rest).trim();
            let slug = raw
                .strip_suffix(".js")
                .unwrap_or(raw)
                .to_ascii_lowercase();
            if let Some(asset) = self.js_assets.get(&slug) {
                return Some(Arc::clone(asset));
            }
        }
        None
    }
}

/// Inject `<script src="/__mendako/js/<slug>.js"></script>` tags (or inline `<script>...</script>`
/// when an asset has `inline: true`) into an HTML payload.
pub fn inject_scripts_into_html(
    html: &[u8],
    slugs: &[String],
    position: InjectPosition,
) -> Vec<u8> {
    let empty = HashMap::new();
    inject_scripts_into_html_with_assets(html, slugs, position, &empty)
}

pub fn inject_scripts_into_html_with_assets(
    html: &[u8],
    slugs: &[String],
    position: InjectPosition,
    js_assets: &HashMap<String, Arc<ProxyJsAssetConfig>>,
) -> Vec<u8> {
    if slugs.is_empty() {
        return html.to_vec();
    }

    let mut snippet = String::new();
    for slug in slugs {
        let clean: String = slug
            .trim()
            .to_ascii_lowercase()
            .chars()
            .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
            .collect();
        if clean.is_empty() {
            continue;
        }
        if let Some(asset) = js_assets.get(&clean)
            && asset.inline
        {
            let escaped = escape_inline_script(&asset.content);
            snippet.push_str("<script>");
            snippet.push_str(&escaped);
            snippet.push_str("</script>");
        } else {
            snippet.push_str(&format!(
                "<script src=\"/__mendako/js/{clean}.js\" defer></script>"
            ));
        }
    }
    if snippet.is_empty() {
        return html.to_vec();
    }

    let lower = String::from_utf8_lossy(html).to_ascii_lowercase();
    let insert_at = match position {
        InjectPosition::HeadStart => find_tag_end(&lower, "<head"),
        InjectPosition::HeadEnd => lower.rfind("</head>"),
        InjectPosition::BodyStart => find_tag_end(&lower, "<body"),
        InjectPosition::BodyEnd => lower.rfind("</body>"),
    };

    if let Some(pos) = insert_at {
        let mut out = Vec::with_capacity(html.len() + snippet.len());
        out.extend_from_slice(&html[..pos]);
        out.extend_from_slice(snippet.as_bytes());
        out.extend_from_slice(&html[pos..]);
        out
    } else {
        let mut out = Vec::with_capacity(html.len() + snippet.len());
        out.extend_from_slice(snippet.as_bytes());
        out.extend_from_slice(html);
        out
    }
}

fn escape_inline_script(content: &str) -> String {
    let bytes = content.as_bytes();
    let needle = b"</script";
    let mut out = String::with_capacity(content.len());
    let mut cursor = 0;
    while cursor + needle.len() <= bytes.len() {
        if bytes[cursor..cursor + needle.len()].eq_ignore_ascii_case(needle) {
            out.push_str("<\\/");
            out.push_str(&content[cursor + 2..cursor + needle.len()]);
            cursor += needle.len();
        } else {
            let ch = content[cursor..].chars().next().unwrap();
            out.push(ch);
            cursor += ch.len_utf8();
        }
    }
    out.push_str(&content[cursor..]);
    out
}

fn find_tag_end(lower_html: &str, tag_prefix: &str) -> Option<usize> {
    let start = lower_html.find(tag_prefix)?;
    let rel_end = lower_html[start..].find('>')?;
    Some(start + rel_end + 1)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolves_internal_proxy_and_same_origin_js_assets() {
        let engine = CompiledRulesEngine::compile(
            &[],
            &[ProxyJsAssetConfig {
                id: "1".into(),
                slug: "dark-fix".into(),
                name: "Dark Fix".into(),
                enabled: true,
                content: "console.log('hi');".into(),
                content_type: None,
                cache_control: None,
                inline: false,
            }],
        );
        assert!(engine.resolve_js_asset("dark-fix.internal-proxy", "/app.js").is_some());
        assert!(engine.resolve_js_asset("x.com", "/__mendako/js/dark-fix.js").is_some());
        assert!(engine.resolve_js_asset("x.com", "/other.js").is_none());
    }

    #[test]
    fn injects_script_at_head_start_and_body_end() {
        let html = b"<html><HEAD><title>t</title></HEAD><body>hi</body></html>";
        let out_head = inject_scripts_into_html(html, &["fix".into()], InjectPosition::HeadStart);
        assert!(String::from_utf8(out_head).unwrap().contains("<HEAD><script src=\"/__mendako/js/fix.js\" defer></script>"));

        let out_head_end = inject_scripts_into_html(html, &["fix".into()], InjectPosition::HeadEnd);
        assert!(String::from_utf8(out_head_end).unwrap().contains("<script src=\"/__mendako/js/fix.js\" defer></script></HEAD>"));

        let out_end = inject_scripts_into_html(html, &["fix".into()], InjectPosition::BodyEnd);
        assert!(String::from_utf8(out_end).unwrap().contains("<script src=\"/__mendako/js/fix.js\" defer></script></body>"));
    }

    #[test]
    fn matches_rules_by_priority_host_and_path() {
        let engine = CompiledRulesEngine::compile(
            &[
                ProxyRuleConfig {
                    id: "2".into(),
                    name: "late".into(),
                    enabled: true,
                    priority: 20,
                    host_pattern: r"example\.com$".into(),
                    action: ProxyRuleAction::Modify,
                    ..Default::default()
                },
                ProxyRuleConfig {
                    id: "1".into(),
                    name: "early".into(),
                    enabled: true,
                    priority: 1,
                    host_pattern: r"example\.com$".into(),
                    path_pattern: Some("^/api/".into()),
                    action: ProxyRuleAction::Block,
                    ..Default::default()
                },
            ],
            &[],
        );
        let matched = engine.match_rules("sub.example.com", "/api/v1");
        assert_eq!(matched.len(), 2);
        assert_eq!(matched[0].cfg.name, "early");
        assert_eq!(matched[1].cfg.name, "late");
    }
}
