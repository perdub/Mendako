#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ClientHelloInfo {
    pub sni: Option<String>,
    pub alpn: Vec<String>,
    pub has_ech: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ClientHelloParseResult {
    Incomplete,
    Invalid,
    Parsed(ClientHelloInfo),
}

/// Parses a TLS record stream containing a ClientHello without terminating TLS.
pub fn parse_tls_record_client_hello(buf: &[u8]) -> ClientHelloParseResult {
    if buf.len() < 5 {
        return ClientHelloParseResult::Incomplete;
    }

    // ContentType = Handshake (0x16), LegacyVersion = 0x0300..=0x0304
    if buf[0] != 0x16 || buf[1] != 0x03 {
        return ClientHelloParseResult::Invalid;
    }

    // Reassemble handshake bytes across one or more TLS records if fragmented
    let mut offset = 0usize;
    let mut handshake_buf = Vec::new();
    let mut expected_handshake_len: Option<usize> = None;

    while offset < buf.len() {
        if buf.len() - offset < 5 {
            return ClientHelloParseResult::Incomplete;
        }
        if buf[offset] != 0x16 || buf[offset + 1] != 0x03 {
            return ClientHelloParseResult::Invalid;
        }
        let rec_len = u16::from_be_bytes([buf[offset + 3], buf[offset + 4]]) as usize;
        let rec_start = offset + 5;
        let rec_end = rec_start.saturating_add(rec_len);
        if rec_end > buf.len() {
            // Partial record; if earlier records already satisfied total_needed, parse them
            handshake_buf.extend_from_slice(&buf[rec_start..]);
            if let Some(total_needed) = expected_handshake_len
                && handshake_buf.len() >= total_needed
            {
                return parse_handshake_client_hello(&handshake_buf[..total_needed]);
            }
            return ClientHelloParseResult::Incomplete;
        }

        handshake_buf.extend_from_slice(&buf[rec_start..rec_end]);
        offset = rec_end;

        if expected_handshake_len.is_none() && handshake_buf.len() >= 4 {
            if handshake_buf[0] != 0x01 {
                return ClientHelloParseResult::Invalid;
            }
            let len = ((handshake_buf[1] as usize) << 16)
                | ((handshake_buf[2] as usize) << 8)
                | (handshake_buf[3] as usize);
            expected_handshake_len = Some(4 + len);
        }

        if let Some(total_needed) = expected_handshake_len
            && handshake_buf.len() >= total_needed
        {
            return parse_handshake_client_hello(&handshake_buf[..total_needed]);
        }
    }

    ClientHelloParseResult::Incomplete
}

/// Parses a raw TLS Handshake message (`0x01 || len(3) || ClientHelloBody`),
/// used both by TLS records and decrypted QUIC CRYPTO frames.
pub fn parse_handshake_client_hello(handshake: &[u8]) -> ClientHelloParseResult {
    if handshake.len() < 4 {
        return ClientHelloParseResult::Incomplete;
    }

    if handshake[0] != 0x01 {
        return ClientHelloParseResult::Invalid;
    }

    let msg_len = ((handshake[1] as usize) << 16)
        | ((handshake[2] as usize) << 8)
        | (handshake[3] as usize);
    let total_len = 4usize.saturating_add(msg_len);
    if handshake.len() < total_len {
        return ClientHelloParseResult::Incomplete;
    }

    let body = &handshake[4..total_len];
    let mut pos = 0usize;

    // client_version (2) + random (32)
    if body.len() < 34 {
        return ClientHelloParseResult::Invalid;
    }
    pos += 34;

    // session_id
    if pos >= body.len() {
        return ClientHelloParseResult::Invalid;
    }
    let session_id_len = body[pos] as usize;
    pos += 1;
    if pos + session_id_len > body.len() {
        return ClientHelloParseResult::Invalid;
    }
    pos += session_id_len;

    // cipher_suites
    if pos + 2 > body.len() {
        return ClientHelloParseResult::Invalid;
    }
    let cipher_len = u16::from_be_bytes([body[pos], body[pos + 1]]) as usize;
    pos += 2;
    if pos + cipher_len > body.len() {
        return ClientHelloParseResult::Invalid;
    }
    pos += cipher_len;

    // compression_methods
    if pos >= body.len() {
        return ClientHelloParseResult::Invalid;
    }
    let comp_len = body[pos] as usize;
    pos += 1;
    if pos + comp_len > body.len() {
        return ClientHelloParseResult::Invalid;
    }
    pos += comp_len;

    // No extensions present
    if pos == body.len() {
        return ClientHelloParseResult::Parsed(ClientHelloInfo {
            sni: None,
            alpn: Vec::new(),
            has_ech: false,
        });
    }

    if pos + 2 > body.len() {
        return ClientHelloParseResult::Invalid;
    }
    let ext_total_len = u16::from_be_bytes([body[pos], body[pos + 1]]) as usize;
    pos += 2;
    if pos + ext_total_len > body.len() {
        return ClientHelloParseResult::Invalid;
    }

    let mut ext_pos = pos;
    let ext_end = pos + ext_total_len;
    let mut sni: Option<String> = None;
    let mut alpn: Vec<String> = Vec::new();
    let mut has_ech = false;

    while ext_pos + 4 <= ext_end {
        let ext_type = u16::from_be_bytes([body[ext_pos], body[ext_pos + 1]]);
        let ext_len = u16::from_be_bytes([body[ext_pos + 2], body[ext_pos + 3]]) as usize;
        ext_pos += 4;
        if ext_pos + ext_len > ext_end {
            return ClientHelloParseResult::Invalid;
        }
        let ext_data = &body[ext_pos..ext_pos + ext_len];

        match ext_type {
            0x0000 => {
                // server_name
                if ext_data.len() >= 2 {
                    let list_len = u16::from_be_bytes([ext_data[0], ext_data[1]]) as usize;
                    let mut p = 2usize;
                    let list_end = (2 + list_len).min(ext_data.len());
                    while p + 3 <= list_end {
                        let name_type = ext_data[p];
                        let name_len = u16::from_be_bytes([ext_data[p + 1], ext_data[p + 2]]) as usize;
                        p += 3;
                        if p + name_len > list_end {
                            break;
                        }
                        if name_type == 0x00
                            && let Ok(name) = std::str::from_utf8(&ext_data[p..p + name_len])
                        {
                            sni = Some(name.to_ascii_lowercase());
                            break;
                        }
                        p += name_len;
                    }
                }
            }
            0x0010 => {
                // application_layer_protocol_negotiation
                if ext_data.len() >= 2 {
                    let list_len = u16::from_be_bytes([ext_data[0], ext_data[1]]) as usize;
                    let mut p = 2usize;
                    let list_end = (2 + list_len).min(ext_data.len());
                    while p < list_end {
                        let proto_len = ext_data[p] as usize;
                        p += 1;
                        if p + proto_len > list_end {
                            break;
                        }
                        if let Ok(proto) = std::str::from_utf8(&ext_data[p..p + proto_len]) {
                            alpn.push(proto.to_string());
                        }
                        p += proto_len;
                    }
                }
            }
            0xfe0d => {
                // encrypted_client_hello (ECH)
                has_ech = true;
            }
            _ => {}
        }

        ext_pos += ext_len;
    }

    ClientHelloParseResult::Parsed(ClientHelloInfo { sni, alpn, has_ech })
}

#[cfg(test)]
pub(crate) mod test_helpers {
    pub fn build_client_hello_handshake(sni: Option<&str>, alpn: &[&str]) -> Vec<u8> {
        let mut ext = Vec::new();
        if let Some(host) = sni {
            let host_bytes = host.as_bytes();
            let entry_len = 3 + host_bytes.len();
            let sni_ext_len = 2 + entry_len;
            ext.extend_from_slice(&0x0000u16.to_be_bytes());
            ext.extend_from_slice(&(sni_ext_len as u16).to_be_bytes());
            ext.extend_from_slice(&(entry_len as u16).to_be_bytes());
            ext.push(0x00);
            ext.extend_from_slice(&(host_bytes.len() as u16).to_be_bytes());
            ext.extend_from_slice(host_bytes);
        }
        if !alpn.is_empty() {
            let mut list = Vec::new();
            for proto in alpn {
                list.push(proto.len() as u8);
                list.extend_from_slice(proto.as_bytes());
            }
            let alpn_ext_len = 2 + list.len();
            ext.extend_from_slice(&0x0010u16.to_be_bytes());
            ext.extend_from_slice(&(alpn_ext_len as u16).to_be_bytes());
            ext.extend_from_slice(&(list.len() as u16).to_be_bytes());
            ext.extend_from_slice(&list);
        }

        let mut body = Vec::new();
        body.extend_from_slice(&0x0303u16.to_be_bytes());
        body.extend_from_slice(&[0x11u8; 32]); // random
        body.push(0); // session id len
        body.extend_from_slice(&2u16.to_be_bytes());
        body.extend_from_slice(&0x1301u16.to_be_bytes()); // TLS_AES_128_GCM_SHA256
        body.push(1);
        body.push(0); // null compression
        body.extend_from_slice(&(ext.len() as u16).to_be_bytes());
        body.extend_from_slice(&ext);

        let mut hs = Vec::with_capacity(4 + body.len());
        hs.push(0x01);
        let len = body.len();
        hs.push(((len >> 16) & 0xff) as u8);
        hs.push(((len >> 8) & 0xff) as u8);
        hs.push((len & 0xff) as u8);
        hs.extend_from_slice(&body);
        hs
    }

    pub fn wrap_tls_record(handshake: &[u8]) -> Vec<u8> {
        let mut rec = Vec::with_capacity(5 + handshake.len());
        rec.push(0x16);
        rec.extend_from_slice(&0x0301u16.to_be_bytes());
        rec.extend_from_slice(&(handshake.len() as u16).to_be_bytes());
        rec.extend_from_slice(handshake);
        rec
    }
}

#[cfg(test)]
mod tests {
    use super::test_helpers::*;
    use super::*;

    #[test]
    fn parses_sni_and_alpn_from_tls_record() {
        let hs = build_client_hello_handshake(Some("DNS.Kursovaya.cv"), &["h2", "http/1.1"]);
        let rec = wrap_tls_record(&hs);

        assert_eq!(parse_tls_record_client_hello(&rec[..10]), ClientHelloParseResult::Incomplete);
        assert_eq!(
            parse_tls_record_client_hello(&rec),
            ClientHelloParseResult::Parsed(ClientHelloInfo {
                sni: Some("dns.kursovaya.cv".to_string()),
                alpn: vec!["h2".to_string(), "http/1.1".to_string()],
                has_ech: false,
            })
        );
    }
}
