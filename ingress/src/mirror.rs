/// Mirror / multi-account hostname parsing and canonical single-label encoding.
///
/// Supports two flows:
/// 1. Plain HTTP multi-label shortcut under a wildcard cert domain:
///    `http://x.com.main.mirror.dns.kursovaya.cv/home`
///    -> HTTP 301 redirect to
///    `https://x-com--main.dns.kursovaya.cv/home`
///    (matches single-level `*.dns.kursovaya.cv` Let's Encrypt certificate without custom CA).
/// 2. Direct single-label canonical host:
///    `x-com--main.dns.kursovaya.cv`
///    -> target host `x.com`, isolated cookie profile `main`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MirrorTarget {
    pub target_host: String,
    pub profile: String,
    pub canonical_host: String,
    pub needs_redirect: bool,
}

pub fn parse_mirror_host(raw_host: &str, mirror_suffix: &str) -> Option<MirrorTarget> {
    let host = raw_host
        .split(':')
        .next()
        .unwrap_or(raw_host)
        .trim()
        .trim_end_matches('.')
        .to_ascii_lowercase();
    let suffix = mirror_suffix
        .trim()
        .trim_start_matches('.')
        .trim_end_matches('.')
        .to_ascii_lowercase();
    if host.is_empty() || suffix.is_empty() {
        return None;
    }

    let suffix_dot = format!(".{suffix}");
    let prefix = host.strip_suffix(&suffix_dot)?;
    if prefix.is_empty() {
        return None;
    }

    // Form 1: multi-label shortcut ending with `.mirror`, e.g. `x.com.main.mirror.<suffix>`
    // or `x.com.mirror.<suffix>` (defaults profile to "mirror").
    if let Some(before_mirror) = prefix.strip_suffix(".mirror") {
        let labels: Vec<&str> = before_mirror.split('.').filter(|s| !s.is_empty()).collect();
        if labels.is_empty() {
            return None;
        }
        let (domain_labels, profile) = if labels.len() >= 3 {
            (&labels[..labels.len() - 1], labels[labels.len() - 1])
        } else {
            (&labels[..], "default")
        };
        let target_host = domain_labels.join(".");
        let encoded_domain = encode_mirror_domain(&target_host);
        let canonical_host = format!("{encoded_domain}--{profile}.{suffix}");
        return Some(MirrorTarget {
            target_host,
            profile: profile.to_string(),
            canonical_host,
            needs_redirect: true,
        });
    }

    // Form 2: canonical single-label host `<encoded-domain>--<profile>.<suffix>`
    if !prefix.contains('.')
        && let Some((encoded_domain, profile)) = prefix.rsplit_once("--")
        && !encoded_domain.is_empty()
        && !profile.is_empty()
    {
        let target_host = decode_mirror_domain(encoded_domain);
        return Some(MirrorTarget {
            target_host,
            profile: profile.to_string(),
            canonical_host: host,
            needs_redirect: false,
        });
    }

    None
}

fn encode_mirror_domain(domain: &str) -> String {
    domain.replace('-', "---").replace('.', "-")
}

fn decode_mirror_domain(encoded: &str) -> String {
    encoded
        .split("---")
        .map(|part| part.replace('-', "."))
        .collect::<Vec<_>>()
        .join("-")
}

/// Build an HTTP 301 redirect response for multi-label mirror shortcuts.
pub fn build_mirror_redirect_response(canonical_host: &str, path_and_query: &str) -> Vec<u8> {
    let trimmed = path_and_query.trim();
    let path = if trimmed.is_empty() {
        "/"
    } else if let Some(rest) = trimmed
        .strip_prefix("http://")
        .or_else(|| trimmed.strip_prefix("https://"))
    {
        match rest.find('/') {
            Some(idx) => &rest[idx..],
            None => "/",
        }
    } else if trimmed.starts_with('/') {
        trimmed
    } else {
        return format!(
            "HTTP/1.1 301 Moved Permanently\r\nLocation: https://{canonical_host}/{trimmed}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
        )
        .into_bytes();
    };
    let location = format!("https://{canonical_host}{path}");
    format!(
        "HTTP/1.1 301 Moved Permanently\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
    )
    .into_bytes()
}

/// Rewrite an upstream `Location` redirect header so a mirror profile keeps navigation
/// inside the isolated canonical mirror origin (e.g. `https://x.com/login` -> `https://x-com--main.dns.kursovaya.cv/login`).
pub fn rewrite_mirror_location(location: &str, mirror: &MirrorTarget) -> Option<String> {
    let trimmed = location.trim();
    for scheme in ["https://", "http://"] {
        if trimmed.len() >= scheme.len() && trimmed[..scheme.len()].eq_ignore_ascii_case(scheme) {
            let rest = &trimmed[scheme.len()..];
            let (authority, path) = match rest.find('/') {
                Some(idx) => (&rest[..idx], &rest[idx..]),
                None => (rest, "/"),
            };
            let host = if authority.starts_with('[') {
                authority
                    .find(']')
                    .map(|end| &authority[..=end])
                    .unwrap_or(authority)
            } else {
                authority.split(':').next().unwrap_or(authority)
            };
            if host.eq_ignore_ascii_case(&mirror.target_host) {
                return Some(format!("https://{}{}", mirror.canonical_host, path));
            }
        }
    }
    None
}

/// Strip `Domain=...` attribute from a `Set-Cookie` header so cookies stay strictly
/// scoped to the isolated mirror profile hostname (`x-com--main.<suffix>`).
pub fn scope_set_cookie_to_mirror(set_cookie: &str) -> String {
    set_cookie
        .split(';')
        .filter(|part| {
            !part
                .trim()
                .to_ascii_lowercase()
                .starts_with("domain=")
        })
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join("; ")
}

/// Rewrite absolute `https://<target_host>` / `http://<target_host>` links inside
/// HTML/JSON mirror responses back to `https://<canonical_host>`, enforcing host boundary
/// so subdomains/lookalikes such as `x.com.evil.com` are NOT modified.
pub fn rewrite_mirror_body_links(body: &[u8], mirror: &MirrorTarget) -> Vec<u8> {
    let Ok(text) = std::str::from_utf8(body) else {
        return body.to_vec();
    };
    let canonical = format!("https://{}", mirror.canonical_host);
    let mut updated = replace_origin_with_boundary(text, &format!("https://{}", mirror.target_host), &canonical);
    updated = replace_origin_with_boundary(&updated, &format!("http://{}", mirror.target_host), &canonical);
    updated.into_bytes()
}

fn replace_origin_with_boundary(input: &str, needle: &str, replacement: &str) -> String {
    if needle.is_empty() {
        return input.to_string();
    }
    let needle_lower = needle.to_ascii_lowercase();
    let needle_bytes = needle_lower.as_bytes();
    let input_bytes = input.as_bytes();
    let mut out = String::with_capacity(input.len());
    let mut cursor = 0;

    while cursor + needle_bytes.len() <= input_bytes.len() {
        if input_bytes[cursor..cursor + needle_bytes.len()]
            .eq_ignore_ascii_case(needle_bytes)
        {
            let after_idx = cursor + needle_bytes.len();
            let next_ch = input[after_idx..].chars().next();
            let is_boundary = matches!(
                next_ch,
                None | Some('/' | '"' | '\'' | '?' | '#' | ':' | ' ' | '\t' | '\r' | '\n' | ')' | ',' | ';' | '>')
            );
            if is_boundary {
                out.push_str(replacement);
            } else {
                out.push_str(&input[cursor..after_idx]);
            }
            cursor = after_idx;
        } else {
            let ch = input[cursor..].chars().next().unwrap();
            out.push(ch);
            cursor += ch.len_utf8();
        }
    }
    out.push_str(&input[cursor..]);
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rewrites_mirror_location_and_scopes_cookies() {
        let mirror =
            parse_mirror_host("x-com--main.dns.kursovaya.cv", "dns.kursovaya.cv").unwrap();
        assert_eq!(
            rewrite_mirror_location("https://x.com/login?next=/home", &mirror).as_deref(),
            Some("https://x-com--main.dns.kursovaya.cv/login?next=/home")
        );
        assert_eq!(
            rewrite_mirror_location("https://other.example/a", &mirror),
            None
        );
        assert_eq!(
            scope_set_cookie_to_mirror("sid=abc; Domain=.x.com; Path=/; HttpOnly; Secure"),
            "sid=abc; Path=/; HttpOnly; Secure"
        );
        let rewritten = rewrite_mirror_body_links(
            br#"<a href="https://x.com/settings">s</a><a href="https://x.com.evil.com/p">e</a>"#,
            &mirror,
        );
        assert_eq!(
            String::from_utf8(rewritten).unwrap(),
            r#"<a href="https://x-com--main.dns.kursovaya.cv/settings">s</a><a href="https://x.com.evil.com/p">e</a>"#
        );
    }

    #[test]
    fn parses_shortcut_and_canonical_mirror_hosts() {
        let shortcut = parse_mirror_host("x.com.main.mirror.dns.kursovaya.cv:80", "dns.kursovaya.cv").unwrap();
        assert_eq!(shortcut.target_host, "x.com");
        assert_eq!(shortcut.profile, "main");
        assert_eq!(shortcut.canonical_host, "x-com--main.dns.kursovaya.cv");
        assert!(shortcut.needs_redirect);

        let default_prof = parse_mirror_host("x.com.mirror.dns.kursovaya.cv", "dns.kursovaya.cv").unwrap();
        assert_eq!(default_prof.target_host, "x.com");
        assert_eq!(default_prof.profile, "default");
        assert_eq!(default_prof.canonical_host, "x-com--default.dns.kursovaya.cv");
        assert!(default_prof.needs_redirect);

        let canonical = parse_mirror_host("x-com--main.dns.kursovaya.cv", "dns.kursovaya.cv").unwrap();
        assert_eq!(canonical.target_host, "x.com");
        assert_eq!(canonical.profile, "main");
        assert!(!canonical.needs_redirect);

        assert!(parse_mirror_host("dns.kursovaya.cv", "dns.kursovaya.cv").is_none());
        assert!(parse_mirror_host("chatgpt.com", "dns.kursovaya.cv").is_none());
    }
}
