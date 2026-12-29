use std::sync::Arc;

use rama::tls::boring::{
    core::{pkey::PKey, rand::rand_bytes},
    server::{EchServerKey, EchServerKeys},
};
use serde::{Deserialize, Serialize};

use crate::config::MitmConfig;

const TLS_EXT_ENCRYPTED_CLIENT_HELLO: u16 = 0xfe0d;
const ECH_CLIENT_HELLO_TYPE_OUTER: u8 = 0;

/// Generated ECH keypair + DNS `ECHConfigList` (RFC 9460 SvcParamKey 5) ready for storage in RAM/DB.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct GeneratedEchKey {
    pub config_id: u8,
    pub public_name: String,
    /// Base64 of the single encoded `ECHConfig` (without list length prefix).
    pub ech_config_base64: String,
    /// Base64 of the encoded `ECHConfigList` (with 2-byte big-endian length prefix) for DNS `ech=`.
    pub ech_config_list_base64: String,
    /// Base64 of the raw 32-byte X25519 HPKE private key.
    pub private_key_base64: String,
}

/// Generate a fresh X25519 ECH keypair, encode the RFC `ECHConfig` and `ECHConfigList`,
/// and validate the result directly through BoringSSL (`EchServerKeys::new`).
pub fn generate_ech_key(public_name: &str, config_id: u8) -> Result<GeneratedEchKey, String> {
    let clean_name = public_name.trim().trim_end_matches('.');
    if clean_name.is_empty() || clean_name.len() > 255 {
        return Err("ECH public_name must be 1..=255 bytes".to_string());
    }

    let mut priv_key = [0u8; 32];
    rand_bytes(&mut priv_key)
        .map_err(|e| format!("BoringSSL rand_bytes failed: {e}"))?;

    // RFC 8410 PKCS#8 wrapper for a raw 32-byte X25519 private key.
    let mut pkcs8 = Vec::with_capacity(48);
    pkcs8.extend_from_slice(&[
        0x30, 0x2e, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x6e, 0x04, 0x22, 0x04,
        0x20,
    ]);
    pkcs8.extend_from_slice(&priv_key);
    let pkey = PKey::private_key_from_der(&pkcs8)
        .map_err(|e| format!("Failed creating X25519 private key: {e}"))?;
    let mut pub_key_buf = [0u8; 32];
    let pub_key = pkey
        .raw_public_key(&mut pub_key_buf)
        .map_err(|e| format!("Failed deriving X25519 public key: {e}"))?;

    // Encode single ECHConfig (version 0xfe0d):
    //   uint16 version (0xfe0d)
    //   uint16 length
    //   ECHConfigContents:
    //     uint8 config_id
    //     uint16 kem_id (0x0020 = DHKEM(X25519, HKDF-SHA256))
    //     opaque public_key<1..2^16-1> (32 bytes)
    //     HpkeSymmetricCipherSuite cipher_suites<4..2^16-4> (HKDF-SHA256 + AES-128-GCM, HKDF-SHA256 + ChaCha20-Poly1305)
    //     uint8 maximum_name_length (64)
    //     opaque public_name<1..255>
    //     Extension extensions<0..2^16-1> (empty)
    let mut contents = Vec::with_capacity(64 + clean_name.len());
    contents.push(config_id);
    contents.extend_from_slice(&0x0020u16.to_be_bytes()); // DHKEM(X25519, HKDF-SHA256)
    contents.extend_from_slice(&(pub_key.len() as u16).to_be_bytes());
    contents.extend_from_slice(&pub_key);
    // cipher_suites: 2 entries * 4 bytes = 8 bytes
    contents.extend_from_slice(&8u16.to_be_bytes());
    contents.extend_from_slice(&0x0001u16.to_be_bytes()); // HKDF-SHA256
    contents.extend_from_slice(&0x0001u16.to_be_bytes()); // AES-128-GCM
    contents.extend_from_slice(&0x0001u16.to_be_bytes()); // HKDF-SHA256
    contents.extend_from_slice(&0x0003u16.to_be_bytes()); // ChaCha20Poly1305
    contents.push(64); // maximum_name_length
    contents.push(clean_name.len() as u8);
    contents.extend_from_slice(clean_name.as_bytes());
    contents.extend_from_slice(&0u16.to_be_bytes()); // extensions length = 0

    let mut single_config = Vec::with_capacity(4 + contents.len());
    single_config.extend_from_slice(&TLS_EXT_ENCRYPTED_CLIENT_HELLO.to_be_bytes());
    single_config.extend_from_slice(&(contents.len() as u16).to_be_bytes());
    single_config.extend_from_slice(&contents);

    // Validate directly inside BoringSSL via rama's EchServerKeys::new!
    let server_keys = build_ech_server_keys(&single_config, &priv_key)?;
    let config_list = server_keys.retry_configs();

    Ok(GeneratedEchKey {
        config_id,
        public_name: clean_name.to_string(),
        ech_config_base64: base64_encode(&single_config),
        ech_config_list_base64: base64_encode(config_list),
        private_key_base64: base64_encode(&priv_key),
    })
}

/// Build and validate BoringSSL `EchServerKeys` from raw config + 32-byte X25519 private key.
pub fn build_ech_server_keys(
    single_config: &[u8],
    private_key: &[u8],
) -> Result<Arc<EchServerKeys>, String> {
    EchServerKeys::new([EchServerKey::new(single_config, private_key, true)])
        .map_err(|e| format!("BoringSSL ECH key validation failed: {e}"))
}

/// Build validated `EchServerKeys` from `MitmConfig` (in-RAM base64 fields).
/// Supports `[current (retry=true), previous (retry=false)]` key rotation so clients
/// holding a cached DNS `ECHConfigList` keep decrypting cleanly during rotation.
pub fn build_ech_server_keys_from_config(
    cfg: &MitmConfig,
) -> Result<Option<Arc<EchServerKeys>>, String> {
    if !cfg.ech_enabled {
        return Ok(None);
    }
    let Some(priv_b64) = cfg
        .ech_private_key_base64
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
    else {
        return Ok(None);
    };
    let priv_key = base64_decode(priv_b64)
        .map_err(|e| format!("Invalid ech_private_key_base64: {e}"))?;

    let single_config = if let Some(cfg_b64) = cfg
        .ech_config_base64
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
    {
        base64_decode(cfg_b64).map_err(|e| format!("Invalid ech_config_base64: {e}"))?
    } else if let Some(list_b64) = cfg
        .ech_config_list_base64
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
    {
        let list = base64_decode(list_b64)
            .map_err(|e| format!("Invalid ech_config_list_base64: {e}"))?;
        extract_first_ech_config(&list)
            .ok_or_else(|| "ech_config_list_base64 does not contain a valid ECHConfig".to_string())?
            .to_vec()
    } else {
        return Ok(None);
    };

    let prev_pair = match (
        cfg.ech_previous_config_base64
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty()),
        cfg.ech_previous_private_key_base64
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty()),
    ) {
        (Some(p_cfg_b64), Some(p_priv_b64)) => {
            let p_cfg = base64_decode(p_cfg_b64)
                .map_err(|e| format!("Invalid ech_previous_config_base64: {e}"))?;
            let p_priv = base64_decode(p_priv_b64)
                .map_err(|e| format!("Invalid ech_previous_private_key_base64: {e}"))?;
            let cur_id = single_config.get(4);
            let prev_id = p_cfg.get(4);
            if cur_id.is_some() && prev_id.is_some() && cur_id != prev_id {
                Some((p_cfg, p_priv))
            } else {
                None
            }
        }
        _ => None,
    };

    if let Some((p_cfg, p_priv)) = prev_pair {
        EchServerKeys::new([
            EchServerKey::new(&single_config, &priv_key, true),
            EchServerKey::new(&p_cfg, &p_priv, false),
        ])
        .map(Some)
        .map_err(|e| format!("BoringSSL ECH rotation key validation failed: {e}"))
    } else {
        build_ech_server_keys(&single_config, &priv_key).map(Some)
    }
}

fn extract_first_ech_config(config_list: &[u8]) -> Option<&[u8]> {
    if config_list.len() < 6 {
        return None;
    }
    let list_len = u16::from_be_bytes([config_list[0], config_list[1]]) as usize;
    let body = config_list.get(2..(2 + list_len).min(config_list.len()))?;
    if body.len() < 4 {
        return None;
    }
    let entry_len = u16::from_be_bytes([body[2], body[3]]) as usize;
    body.get(0..4 + entry_len)
}

pub fn base64_decode(input: &str) -> Result<Vec<u8>, String> {
    fn val(b: u8) -> Option<u8> {
        match b {
            b'A'..=b'Z' => Some(b - b'A'),
            b'a'..=b'z' => Some(b - b'a' + 26),
            b'0'..=b'9' => Some(b - b'0' + 52),
            b'+' => Some(62),
            b'/' => Some(63),
            _ => None,
        }
    }

    let cleaned: Vec<u8> = input
        .bytes()
        .filter(|b| !b.is_ascii_whitespace())
        .collect();
    if cleaned.is_empty() {
        return Ok(Vec::new());
    }
    if cleaned.len() % 4 != 0 {
        return Err("base64 length must be a multiple of 4".to_string());
    }

    let mut out = Vec::with_capacity((cleaned.len() / 4) * 3);
    for chunk in cleaned.chunks_exact(4) {
        let a = val(chunk[0]).ok_or_else(|| "invalid base64 character".to_string())?;
        let b = val(chunk[1]).ok_or_else(|| "invalid base64 character".to_string())?;
        out.push((a << 2) | (b >> 4));
        if chunk[2] != b'=' {
            let c = val(chunk[2]).ok_or_else(|| "invalid base64 character".to_string())?;
            out.push(((b & 0x0f) << 4) | (c >> 2));
            if chunk[3] != b'=' {
                let d = val(chunk[3]).ok_or_else(|| "invalid base64 character".to_string())?;
                out.push(((c & 0x03) << 6) | d);
            }
        }
    }
    Ok(out)
}

fn base64_encode(input: &[u8]) -> String {
    const TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(input.len().div_ceil(3) * 4);
    for chunk in input.chunks(3) {
        let b0 = chunk[0];
        let b1 = if chunk.len() > 1 { chunk[1] } else { 0 };
        let b2 = if chunk.len() > 2 { chunk[2] } else { 0 };
        out.push(TABLE[(b0 >> 2) as usize] as char);
        out.push(TABLE[(((b0 & 0x03) << 4) | (b1 >> 4)) as usize] as char);
        if chunk.len() > 1 {
            out.push(TABLE[(((b1 & 0x0f) << 2) | (b2 >> 6)) as usize] as char);
        } else {
            out.push('=');
        }
        if chunk.len() > 2 {
            out.push(TABLE[(b2 & 0x3f) as usize] as char);
        } else {
            out.push('=');
        }
    }
    out
}

/// Metadata extracted from a TLS `ClientHello` `encrypted_client_hello` (`0xfe0d`) extension.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EchExtensionInfo {
    pub is_outer: bool,
    pub config_id: u8,
    pub kdf_id: u16,
    pub aead_id: u16,
    pub enc_len: usize,
    pub payload_len: usize,
}

/// Parse the `encrypted_client_hello` (`0xfe0d`) extension from a raw TLS ClientHello record.
/// Accepts either a full TLS record (starting with 0x16 0x03 ..) or raw handshake bytes.
pub fn parse_ech_extension(raw: &[u8]) -> Option<EchExtensionInfo> {
    let hs = if raw.len() >= 5 && raw[0] == 0x16 && raw[1] == 0x03 {
        let rec_len = u16::from_be_bytes([raw[3], raw[4]]) as usize;
        raw.get(5..(5 + rec_len).min(raw.len()))?
    } else {
        raw
    };

    // Handshake header: msg_type (1) == ClientHello (1), length (3)
    if hs.len() < 4 + 2 + 32 + 1 || hs[0] != 0x01 {
        return None;
    }
    let mut pos = 4 + 2 + 32; // type+len + legacy_version + random

    // legacy_session_id
    let sid_len = *hs.get(pos)? as usize;
    pos = pos.checked_add(1 + sid_len)?;

    // cipher_suites
    if hs.len() < pos + 2 {
        return None;
    }
    let cs_len = u16::from_be_bytes([hs[pos], hs[pos + 1]]) as usize;
    pos = pos.checked_add(2 + cs_len)?;

    // legacy_compression_methods
    let comp_len = *hs.get(pos)? as usize;
    pos = pos.checked_add(1 + comp_len)?;

    // extensions length
    if hs.len() < pos + 2 {
        return None;
    }
    let exts_len = u16::from_be_bytes([hs[pos], hs[pos + 1]]) as usize;
    pos += 2;
    let exts_end = (pos + exts_len).min(hs.len());

    while pos + 4 <= exts_end {
        let ext_type = u16::from_be_bytes([hs[pos], hs[pos + 1]]);
        let ext_len = u16::from_be_bytes([hs[pos + 2], hs[pos + 3]]) as usize;
        pos += 4;
        if pos + ext_len > exts_end {
            break;
        }
        let body = &hs[pos..pos + ext_len];
        pos += ext_len;

        if ext_type == TLS_EXT_ENCRYPTED_CLIENT_HELLO {
            return parse_ech_body(body);
        }
    }

    None
}

fn parse_ech_body(body: &[u8]) -> Option<EchExtensionInfo> {
    if body.is_empty() {
        return None;
    }
    let ech_type = body[0];
    if ech_type != ECH_CLIENT_HELLO_TYPE_OUTER {
        return Some(EchExtensionInfo {
            is_outer: false,
            config_id: 0,
            kdf_id: 0,
            aead_id: 0,
            enc_len: 0,
            payload_len: body.len().saturating_sub(1),
        });
    }
    // Outer ECHClientHello:
    //   type (1) + kdf_id (2) + aead_id (2) + config_id (1) + enc (u16 len + bytes) + payload (u16 len + bytes)
    if body.len() < 1 + 2 + 2 + 1 + 2 {
        return None;
    }
    let kdf_id = u16::from_be_bytes([body[1], body[2]]);
    let aead_id = u16::from_be_bytes([body[3], body[4]]);
    let config_id = body[5];
    let enc_len = u16::from_be_bytes([body[6], body[7]]) as usize;
    let payload_offset = 8 + enc_len;
    let payload_len = if body.len() >= payload_offset + 2 {
        u16::from_be_bytes([body[payload_offset], body[payload_offset + 1]]) as usize
    } else {
        0
    };
    Some(EchExtensionInfo {
        is_outer: true,
        config_id,
        kdf_id,
        aead_id,
        enc_len,
        payload_len,
    })
}

/// Decides whether an incoming ClientHello with `sni` matches the configured ECH
/// `public_name` and should transparently fall back over L4 TCP to the real cover origin
/// when HPKE decryption is not applicable (e.g. active probe, GREASE, or stale key).
pub fn ech_cover_fallback_target<'a>(
    mitm_cfg: &'a MitmConfig,
    sni: Option<&str>,
    ech_info: Option<&EchExtensionInfo>,
) -> Option<&'a str> {
    if !mitm_cfg.ech_enabled {
        return None;
    }
    let public_name = mitm_cfg
        .ech_public_name
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())?;
    let fallback = mitm_cfg
        .ech_fallback_address
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())?;

    let incoming_sni = sni?.trim().trim_end_matches('.');
    if !incoming_sni.eq_ignore_ascii_case(public_name.trim_end_matches('.')) {
        return None;
    }

    // If it carries no outer ECH extension (plain probe to public_name), always forward to real cover site.
    match ech_info {
        Some(info) if info.is_outer => None,
        _ => Some(fallback),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn build_synthetic_client_hello(ech_ext_body: Option<&[u8]>) -> Vec<u8> {
        let mut exts = Vec::new();
        if let Some(body) = ech_ext_body {
            exts.extend_from_slice(&TLS_EXT_ENCRYPTED_CLIENT_HELLO.to_be_bytes());
            exts.extend_from_slice(&(body.len() as u16).to_be_bytes());
            exts.extend_from_slice(body);
        }

        let mut hs = Vec::new();
        hs.push(0x01); // ClientHello
        hs.extend_from_slice(&[0x00, 0x00, 0x00]); // length placeholder
        hs.extend_from_slice(&[0x03, 0x03]); // TLS 1.2 legacy version
        hs.extend_from_slice(&[0xaa; 32]); // random
        hs.push(0x00); // session_id_len = 0
        hs.extend_from_slice(&[0x00, 0x02, 0x13, 0x01]); // cipher_suites
        hs.extend_from_slice(&[0x01, 0x00]); // compression
        hs.extend_from_slice(&(exts.len() as u16).to_be_bytes());
        hs.extend_from_slice(&exts);

        let hs_len = hs.len() - 4;
        hs[1] = ((hs_len >> 16) & 0xff) as u8;
        hs[2] = ((hs_len >> 8) & 0xff) as u8;
        hs[3] = (hs_len & 0xff) as u8;

        let mut rec = Vec::new();
        rec.extend_from_slice(&[0x16, 0x03, 0x01]);
        rec.extend_from_slice(&(hs.len() as u16).to_be_bytes());
        rec.extend_from_slice(&hs);
        rec
    }

    #[test]
    fn parses_outer_ech_extension_from_client_hello() {
        let mut body = vec![0x00, 0x00, 0x01, 0x00, 0x01, 0x42]; // outer, HKDF-SHA256, AES-128-GCM, config_id=0x42
        body.extend_from_slice(&[0x00, 0x04, 1, 2, 3, 4]); // enc (4 bytes)
        body.extend_from_slice(&[0x00, 0x03, 9, 8, 7]); // payload (3 bytes)
        let ch = build_synthetic_client_hello(Some(&body));

        let info = parse_ech_extension(&ch).expect("expected ECH extension");
        assert!(info.is_outer);
        assert_eq!(info.config_id, 0x42);
        assert_eq!(info.kdf_id, 0x0001);
        assert_eq!(info.aead_id, 0x0001);
        assert_eq!(info.enc_len, 4);
        assert_eq!(info.payload_len, 3);
    }

    #[test]
    fn returns_none_without_ech_and_routes_plain_probe_to_cover() {
        let ch = build_synthetic_client_hello(None);
        assert!(parse_ech_extension(&ch).is_none());

        let cfg = MitmConfig {
            ech_enabled: true,
            ech_public_name: Some("ech.dns.kursovaya.cv".into()),
            ech_fallback_address: Some("142.250.185.14:443".into()),
            ..MitmConfig::default()
        };
        assert_eq!(
            ech_cover_fallback_target(&cfg, Some("ech.dns.kursovaya.cv"), None),
            Some("142.250.185.14:443")
        );
        assert_eq!(
            ech_cover_fallback_target(&cfg, Some("chatgpt.com"), None),
            None
        );
    }

    #[test]
    fn generates_boringssl_validated_ech_key_and_config_list() {
        let key = generate_ech_key("ech.dns.kursovaya.cv", 0x77)
            .expect("ECH key generation & BoringSSL validation failed");
        assert_eq!(key.config_id, 0x77);
        assert_eq!(key.public_name, "ech.dns.kursovaya.cv");
        assert!(!key.ech_config_base64.is_empty());
        assert!(!key.ech_config_list_base64.is_empty());
        assert!(!key.private_key_base64.is_empty());

        let cfg = MitmConfig {
            ech_enabled: true,
            ech_config_base64: Some(key.ech_config_base64.clone()),
            ech_config_list_base64: Some(key.ech_config_list_base64.clone()),
            ech_private_key_base64: Some(key.private_key_base64.clone()),
            ech_public_name: Some(key.public_name.clone()),
            ..MitmConfig::default()
        };
        assert!(build_ech_server_keys_from_config(&cfg).unwrap().is_some());

        // Also works when only ech_config_list_base64 + private key are present.
        let cfg_list_only = MitmConfig {
            ech_config_base64: None,
            ..cfg
        };
        assert!(
            build_ech_server_keys_from_config(&cfg_list_only)
                .unwrap()
                .is_some()
        );
    }

    #[tokio::test]
    async fn ech_server_keys_decrypt_client_hello_inner_sni() {
        use rama::tls::boring::core::{
            ssl::{NameType, SslAcceptor, SslConnector, SslMethod, SslVerifyMode, SslVersion},
            tokio::{accept as boring_accept, connect as boring_connect},
            x509::X509,
        };
        use rcgen::{CertificateParams, KeyPair, PKCS_ECDSA_P256_SHA256};
        use tokio::net::{TcpListener, TcpStream};

        let generated = generate_ech_key("ech.cover.test", 0x55).unwrap();
        let cfg = MitmConfig {
            ech_enabled: true,
            ech_config_base64: Some(generated.ech_config_base64.clone()),
            ech_config_list_base64: Some(generated.ech_config_list_base64.clone()),
            ech_private_key_base64: Some(generated.private_key_base64.clone()),
            ech_public_name: Some(generated.public_name.clone()),
            ..MitmConfig::default()
        };
        let ech_keys = build_ech_server_keys_from_config(&cfg).unwrap().unwrap();
        let ech_config_list = base64_decode(&generated.ech_config_list_base64).unwrap();

        let params = CertificateParams::new(vec!["secret.inner.test".to_string()]).unwrap();
        let key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
        let cert = params.self_signed(&key).unwrap();

        let mut acceptor_builder =
            SslAcceptor::mozilla_intermediate_v5(SslMethod::tls_server()).unwrap();
        acceptor_builder
            .set_min_proto_version(Some(SslVersion::TLS1_3))
            .unwrap();
        acceptor_builder
            .set_max_proto_version(Some(SslVersion::TLS1_3))
            .unwrap();
        acceptor_builder
            .set_certificate(&X509::from_pem(cert.pem().as_bytes()).unwrap())
            .unwrap();
        acceptor_builder
            .set_private_key(&PKey::private_key_from_pem(key.serialize_pem().as_bytes()).unwrap())
            .unwrap();
        let acceptor = acceptor_builder.build();
        ech_keys.install(acceptor.context()).unwrap();

        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();

        let server_task = tokio::spawn(async move {
            let (tcp, _) = listener.accept().await.unwrap();
            let tls = boring_accept(&acceptor, tcp).await.unwrap();
            let accepted = tls.ssl().ech_accepted();
            let sni = tls
                .ssl()
                .servername(NameType::HOST_NAME)
                .map(|s| s.to_string());
            (accepted, sni)
        });

        let mut conn_builder = SslConnector::builder(SslMethod::tls()).unwrap();
        conn_builder.set_verify(SslVerifyMode::NONE);
        conn_builder
            .set_min_proto_version(Some(SslVersion::TLS1_3))
            .unwrap();
        conn_builder
            .set_max_proto_version(Some(SslVersion::TLS1_3))
            .unwrap();
        let connector = conn_builder.build();
        let mut client_cfg = connector.configure().unwrap().verify_hostname(false);
        client_cfg.set_ech_config_list(&ech_config_list).unwrap();

        let tcp = TcpStream::connect(addr).await.unwrap();
        let _client_tls = tokio::time::timeout(
            std::time::Duration::from_secs(5),
            boring_connect(client_cfg, Some("secret.inner.test"), tcp),
        )
        .await
        .expect("ECH TLS handshake timed out")
        .expect("ECH TLS handshake failed");

        let (ech_accepted, inner_sni) = server_task.await.unwrap();
        assert!(ech_accepted, "Expected BoringSSL server to accept ECH");
        assert_eq!(inner_sni.as_deref(), Some("secret.inner.test"));
    }

    #[tokio::test]
    async fn ech_key_rotation_accepts_previous_and_advertises_only_current() {
        use rama::tls::boring::core::{
            ssl::{NameType, SslAcceptor, SslConnector, SslMethod, SslVerifyMode, SslVersion},
            tokio::{accept as boring_accept, connect as boring_connect},
            x509::X509,
        };
        use rcgen::{CertificateParams, KeyPair, PKCS_ECDSA_P256_SHA256};
        use tokio::net::{TcpListener, TcpStream};

        let old_key = generate_ech_key("ech.cover.test", 0x11).unwrap();
        let new_key = generate_ech_key("ech.cover.test", 0x22).unwrap();

        let cfg = MitmConfig {
            ech_enabled: true,
            ech_config_base64: Some(new_key.ech_config_base64.clone()),
            ech_config_list_base64: Some(new_key.ech_config_list_base64.clone()),
            ech_private_key_base64: Some(new_key.private_key_base64.clone()),
            ech_previous_config_base64: Some(old_key.ech_config_base64.clone()),
            ech_previous_private_key_base64: Some(old_key.private_key_base64.clone()),
            ech_public_name: Some("ech.cover.test".to_string()),
            ..MitmConfig::default()
        };
        let rotated_keys = build_ech_server_keys_from_config(&cfg).unwrap().unwrap();
        assert_eq!(
            rotated_keys.retry_configs(),
            base64_decode(&new_key.ech_config_list_base64).unwrap().as_slice(),
            "Retry configs must advertise only the current ECH key"
        );

        let params = CertificateParams::new(vec!["rotated.inner.test".to_string()]).unwrap();
        let key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
        let cert = params.self_signed(&key).unwrap();
        let mut acceptor_builder =
            SslAcceptor::mozilla_intermediate_v5(SslMethod::tls_server()).unwrap();
        acceptor_builder
            .set_min_proto_version(Some(SslVersion::TLS1_3))
            .unwrap();
        acceptor_builder
            .set_max_proto_version(Some(SslVersion::TLS1_3))
            .unwrap();
        acceptor_builder
            .set_certificate(&X509::from_pem(cert.pem().as_bytes()).unwrap())
            .unwrap();
        acceptor_builder
            .set_private_key(&PKey::private_key_from_pem(key.serialize_pem().as_bytes()).unwrap())
            .unwrap();
        let acceptor = acceptor_builder.build();
        rotated_keys.install(acceptor.context()).unwrap();

        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let server_task = tokio::spawn(async move {
            let (tcp, _) = listener.accept().await.unwrap();
            let tls = boring_accept(&acceptor, tcp).await.unwrap();
            (
                tls.ssl().ech_accepted(),
                tls.ssl().servername(NameType::HOST_NAME).map(|s| s.to_string()),
            )
        });

        let mut conn_builder = SslConnector::builder(SslMethod::tls()).unwrap();
        conn_builder.set_verify(SslVerifyMode::NONE);
        conn_builder
            .set_min_proto_version(Some(SslVersion::TLS1_3))
            .unwrap();
        conn_builder
            .set_max_proto_version(Some(SslVersion::TLS1_3))
            .unwrap();
        let connector = conn_builder.build();
        let mut client_cfg = connector.configure().unwrap().verify_hostname(false);
        let old_ecl = base64_decode(&old_key.ech_config_list_base64).unwrap();
        client_cfg.set_ech_config_list(&old_ecl).unwrap();

        let tcp = TcpStream::connect(addr).await.unwrap();
        let _tls = tokio::time::timeout(
            std::time::Duration::from_secs(5),
            boring_connect(client_cfg, Some("rotated.inner.test"), tcp),
        )
        .await
        .expect("rotated ECH handshake timed out")
        .expect("rotated ECH handshake failed");

        let (accepted, inner) = server_task.await.unwrap();
        assert!(accepted, "Server must still accept previous ECH key during rotation");
        assert_eq!(inner.as_deref(), Some("rotated.inner.test"));
    }
}
