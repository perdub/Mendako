#[derive(Debug, Clone, PartialEq, Eq)]
pub struct HttpHeadInfo {
    pub host: Option<String>,
    pub path: String,
    pub is_acme_challenge: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum HttpHeadParseResult {
    Incomplete,
    Invalid,
    Parsed(HttpHeadInfo),
}

pub fn parse_http_head(buf: &[u8]) -> HttpHeadParseResult {
    let Some(header_end) = find_double_crlf(buf) else {
        if buf.len() > 16 * 1024 {
            return HttpHeadParseResult::Invalid;
        }
        return HttpHeadParseResult::Incomplete;
    };

    let Ok(text) = std::str::from_utf8(&buf[..header_end]) else {
        return HttpHeadParseResult::Invalid;
    };

    let mut lines = text.split("\r\n");
    let Some(request_line) = lines.next() else {
        return HttpHeadParseResult::Invalid;
    };

    let mut parts = request_line.split_whitespace();
    let _method = parts.next();
    let path = parts.next().unwrap_or("/").to_string();
    let is_acme_challenge = path.starts_with("/.well-known/acme-challenge/");

    let mut host: Option<String> = None;
    for line in lines {
        if let Some((name, value)) = line.split_once(':')
            && name.trim().eq_ignore_ascii_case("host")
        {
            host = normalize_host_header(value);
            break;
        }
    }

    HttpHeadParseResult::Parsed(HttpHeadInfo {
        host,
        path,
        is_acme_challenge,
    })
}

fn find_double_crlf(buf: &[u8]) -> Option<usize> {
    buf.windows(4).position(|w| w == b"\r\n\r\n")
}

fn normalize_host_header(raw: &str) -> Option<String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return None;
    }

    // Handle bracketed IPv6 [::1]:80 or hostname:80
    let host = if trimmed.starts_with('[') {
        if let Some(end_bracket) = trimmed.find(']') {
            &trimmed[..=end_bracket]
        } else {
            trimmed
        }
    } else if let Some((h, _port)) = trimmed.split_once(':') {
        h
    } else {
        trimmed
    };

    let clean = host.trim().trim_end_matches('.').to_ascii_lowercase();
    if clean.is_empty() {
        None
    } else {
        Some(clean)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn extracts_host_and_acme_path() {
        let req = b"GET /.well-known/acme-challenge/abc123 HTTP/1.1\r\nHost: Admin.Kursovaya.CV:80\r\n\r\n";
        assert_eq!(
            parse_http_head(req),
            HttpHeadParseResult::Parsed(HttpHeadInfo {
                host: Some("admin.kursovaya.cv".to_string()),
                path: "/.well-known/acme-challenge/abc123".to_string(),
                is_acme_challenge: true,
            })
        );
    }
}
