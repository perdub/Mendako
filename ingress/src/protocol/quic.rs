use std::collections::BTreeMap;

use aes::cipher::{BlockEncrypt, KeyInit};
use aes::Aes128;
use aes_gcm::{aead::AeadInPlace, Aes128Gcm, Nonce};
use hkdf::Hkdf;
use sha2::Sha256;

use super::tls::{self, ClientHelloInfo, ClientHelloParseResult};

pub const QUIC_V1: u32 = 0x0000_0001;
pub const QUIC_V2: u32 = 0x6b33_43cf;

const QUIC_V1_INITIAL_SALT: [u8; 20] = [
    0x38, 0x76, 0x2c, 0xf7, 0xf5, 0x59, 0x34, 0xb3, 0x4d, 0x17, 0x9a, 0xe6, 0xa4, 0xc8, 0x0c, 0xad,
    0xcc, 0xbb, 0x7f, 0x0a,
];

const QUIC_V2_INITIAL_SALT: [u8; 20] = [
    0x0d, 0xed, 0xe3, 0xde, 0xf7, 0x00, 0xa6, 0xdb, 0x81, 0x93, 0x81, 0xbe, 0x6e, 0x26, 0x9d, 0xcb,
    0xf9, 0xbd, 0x2e, 0xd9,
];

#[derive(Debug, Clone)]
pub struct DecryptedInitialHeader {
    pub dcid: Vec<u8>,
    pub version: u32,
    pub crypto_chunks: Vec<(usize, Vec<u8>)>,
}

#[derive(Debug, Default)]
pub struct CryptoStreamReassembler {
    chunks: BTreeMap<usize, Vec<u8>>,
    total_bytes: usize,
}

impl CryptoStreamReassembler {
    pub fn push(&mut self, offset: usize, data: &[u8], max_cap: usize) -> bool {
        if data.is_empty() {
            return true;
        }

        if let Some(existing) = self.chunks.get_mut(&offset) {
            if existing.len() >= data.len() {
                return true;
            }
            let diff = data.len() - existing.len();
            if self.total_bytes.saturating_add(diff) > max_cap {
                return false;
            }
            self.total_bytes += diff;
            *existing = data.to_vec();
            return true;
        }

        if self.total_bytes.saturating_add(data.len()) > max_cap {
            return false;
        }
        self.total_bytes += data.len();
        self.chunks.insert(offset, data.to_vec());
        true
    }

    /// Assembles contiguous prefix starting at offset 0 and tries parsing ClientHello.
    pub fn try_parse_client_hello(&self) -> ClientHelloParseResult {
        let mut assembled = Vec::new();
        let mut cursor = 0usize;

        for (&offset, slice) in &self.chunks {
            if offset > cursor {
                break;
            }
            let overlap = cursor - offset;
            if overlap < slice.len() {
                assembled.extend_from_slice(&slice[overlap..]);
                cursor += slice.len() - overlap;
            }
        }

        if assembled.is_empty() {
            return ClientHelloParseResult::Incomplete;
        }

        tls::parse_handshake_client_hello(&assembled)
    }
}

pub fn peek_initial_dcid(datagram: &[u8]) -> Option<Vec<u8>> {
    if datagram.len() < 6 {
        return None;
    }
    let first = datagram[0];
    if (first & 0x80) == 0 || (first & 0x40) == 0 {
        return None;
    }
    let version = u32::from_be_bytes([datagram[1], datagram[2], datagram[3], datagram[4]]);
    if version != QUIC_V1 && version != QUIC_V2 {
        return None;
    }
    let dcid_len = datagram[5] as usize;
    if dcid_len > 20 || 6 + dcid_len > datagram.len() {
        return None;
    }
    Some(datagram[6..6 + dcid_len].to_vec())
}

/// Inspects a QUIC UDP datagram (which may contain coalesced QUIC packets) for an Initial packet,
/// decrypts its RFC 9001 Initial payload, and extracts any CRYPTO frame fragments.
pub fn extract_initial_crypto_from_datagram(datagram: &[u8]) -> Option<DecryptedInitialHeader> {
    let mut pos = 0usize;
    let mut first_dcid: Option<Vec<u8>> = None;
    let mut first_version = 0u32;
    let mut all_chunks: Vec<(usize, Vec<u8>)> = Vec::new();

    while pos + 7 <= datagram.len() {
        let first = datagram[pos];
        // Long header + fixed bit must be set
        if (first & 0x80) == 0 || (first & 0x40) == 0 {
            break;
        }

        let version = u32::from_be_bytes([
            datagram[pos + 1],
            datagram[pos + 2],
            datagram[pos + 3],
            datagram[pos + 4],
        ]);
        if version != QUIC_V1 && version != QUIC_V2 {
            break;
        }

        let raw_type = (first & 0x30) >> 4;
        let is_initial = match version {
            QUIC_V1 => raw_type == 0x00,
            QUIC_V2 => raw_type == 0x01,
            _ => false,
        };

        let mut p = pos + 5;
        let Some(&dcid_byte) = datagram.get(p) else {
            break;
        };
        let dcid_len = dcid_byte as usize;
        p += 1;
        if dcid_len > 20 || p + dcid_len >= datagram.len() {
            break;
        }
        let dcid = &datagram[p..p + dcid_len];
        p += dcid_len;

        let Some(&scid_byte) = datagram.get(p) else {
            break;
        };
        let scid_len = scid_byte as usize;
        p += 1;
        if scid_len > 20 || p + scid_len > datagram.len() {
            break;
        }
        p += scid_len;

        if is_initial {
            let Some((token_len, used)) = read_varint(&datagram[p..]) else {
                break;
            };
            p += used;
            let Ok(token_len) = usize::try_from(token_len) else {
                break;
            };
            let Some(next_p) = p.checked_add(token_len) else {
                break;
            };
            p = next_p;
            if p >= datagram.len() {
                break;
            }
        }

        let Some((payload_len, used)) = read_varint(&datagram[p..]) else {
            break;
        };
        p += used;
        let Ok(payload_len) = usize::try_from(payload_len) else {
            break;
        };
        let pn_offset = p;
        let Some(packet_end) = pn_offset.checked_add(payload_len) else {
            break;
        };
        if packet_end > datagram.len() {
            break;
        }

        if is_initial
            && let Some(chunks) = decrypt_initial_packet(&datagram[pos..packet_end], pn_offset - pos, version, dcid)
        {
            if first_dcid.is_none() {
                first_dcid = Some(dcid.to_vec());
                first_version = version;
            }
            all_chunks.extend(chunks);
        }

        pos = packet_end;
    }

    first_dcid.map(|dcid| DecryptedInitialHeader {
        dcid,
        version: first_version,
        crypto_chunks: all_chunks,
    })
}

pub fn try_single_packet_sni(datagram: &[u8]) -> Option<ClientHelloInfo> {
    let init = extract_initial_crypto_from_datagram(datagram)?;
    let mut reassembler = CryptoStreamReassembler::default();
    for (offset, data) in &init.crypto_chunks {
        reassembler.push(*offset, data, 16 * 1024);
    }
    match reassembler.try_parse_client_hello() {
        ClientHelloParseResult::Parsed(info) => Some(info),
        _ => None,
    }
}

fn decrypt_initial_packet(
    packet: &[u8],
    pn_offset: usize,
    version: u32,
    dcid: &[u8],
) -> Option<Vec<(usize, Vec<u8>)>> {
    // Sample starts 4 bytes after pn_offset and is 16 bytes long
    if pn_offset + 4 + 16 > packet.len() {
        return None;
    }

    let (key, iv, hp_key) = derive_client_initial_keys(version, dcid)?;

    let sample = &packet[pn_offset + 4..pn_offset + 20];
    let hp_cipher = Aes128::new_from_slice(&hp_key).ok()?;
    let mut mask = aes::Block::clone_from_slice(sample);
    hp_cipher.encrypt_block(&mut mask);

    let first_byte = packet[0] ^ (mask[0] & 0x0f);
    let pn_len = ((first_byte & 0x03) + 1) as usize;
    if pn_offset + pn_len + 16 > packet.len() {
        return None;
    }

    let mut header = packet[..pn_offset + pn_len].to_vec();
    header[0] = first_byte;
    let mut pn_value: u64 = 0;
    for i in 0..pn_len {
        let b = packet[pn_offset + i] ^ mask[1 + i];
        header[pn_offset + i] = b;
        pn_value = (pn_value << 8) | (b as u64);
    }

    let mut nonce_bytes = iv;
    let pn_be = pn_value.to_be_bytes();
    for i in 0..8 {
        nonce_bytes[4 + i] ^= pn_be[i];
    }

    let mut buffer = packet[pn_offset + pn_len..].to_vec();
    let cipher = Aes128Gcm::new_from_slice(&key).ok()?;
    cipher
        .decrypt_in_place(Nonce::from_slice(&nonce_bytes), &header, &mut buffer)
        .ok()?;

    Some(extract_crypto_frames(&buffer))
}

fn derive_client_initial_keys(version: u32, dcid: &[u8]) -> Option<([u8; 16], [u8; 12], [u8; 16])> {
    let salt = match version {
        QUIC_V1 => &QUIC_V1_INITIAL_SALT,
        QUIC_V2 => &QUIC_V2_INITIAL_SALT,
        _ => return None,
    };

    let initial_hkdf = Hkdf::<Sha256>::new(Some(salt), dcid);
    let mut client_initial_secret = [0u8; 32];
    hkdf_expand_label(&initial_hkdf, b"client in", &mut client_initial_secret)?;

    let client_hkdf = Hkdf::<Sha256>::from_prk(&client_initial_secret).ok()?;
    let (key_label, iv_label, hp_label): (&[u8], &[u8], &[u8]) = match version {
        QUIC_V2 => (b"quicv2 key", b"quicv2 iv", b"quicv2 hp"),
        _ => (b"quic key", b"quic iv", b"quic hp"),
    };

    let mut key = [0u8; 16];
    let mut iv = [0u8; 12];
    let mut hp = [0u8; 16];
    hkdf_expand_label(&client_hkdf, key_label, &mut key)?;
    hkdf_expand_label(&client_hkdf, iv_label, &mut iv)?;
    hkdf_expand_label(&client_hkdf, hp_label, &mut hp)?;
    Some((key, iv, hp))
}

fn hkdf_expand_label(hkdf: &Hkdf<Sha256>, label: &[u8], out: &mut [u8]) -> Option<()> {
    let mut info = Vec::with_capacity(2 + 1 + 6 + label.len() + 1);
    info.extend_from_slice(&(out.len() as u16).to_be_bytes());
    let full_label_len = 6 + label.len();
    info.push(full_label_len as u8);
    info.extend_from_slice(b"tls13 ");
    info.extend_from_slice(label);
    info.push(0); // empty context
    hkdf.expand(&info, out).ok()
}

fn extract_crypto_frames(payload: &[u8]) -> Vec<(usize, Vec<u8>)> {
    let mut out = Vec::new();
    let mut p = 0usize;

    while p < payload.len() {
        let frame_type = payload[p];
        p += 1;
        match frame_type {
            0x00 | 0x01 => continue, // PADDING / PING
            0x06 => {
                // CRYPTO: offset (varint), length (varint), data
                let Some((offset, u1)) = read_varint(&payload[p..]) else {
                    break;
                };
                p += u1;
                let Some((len, u2)) = read_varint(&payload[p..]) else {
                    break;
                };
                p += u2;
                let Ok(offset) = usize::try_from(offset) else {
                    break;
                };
                let Ok(len) = usize::try_from(len) else {
                    break;
                };
                if p + len > payload.len() {
                    break;
                }
                out.push((offset, payload[p..p + len].to_vec()));
                p += len;
            }
            0x02 | 0x03 => {
                // ACK frame (RFC 9000 19.3): largest, delay, range_count, first_range, then range_count * (gap, len)
                let Some((_, u1)) = read_varint(&payload[p..]) else { break };
                p += u1;
                let Some((_, u2)) = read_varint(&payload[p..]) else { break };
                p += u2;
                let Some((range_count, u3)) = read_varint(&payload[p..]) else { break };
                p += u3;
                let Some((_, u4)) = read_varint(&payload[p..]) else { break };
                p += u4;

                let Ok(range_count) = usize::try_from(range_count) else { break };
                let mut ok = true;
                for _ in 0..range_count {
                    let Some((_, ug)) = read_varint(&payload[p..]) else { ok = false; break };
                    p += ug;
                    let Some((_, ul)) = read_varint(&payload[p..]) else { ok = false; break };
                    p += ul;
                }
                if !ok {
                    break;
                }

                if frame_type == 0x03 {
                    // ECN counts: ect0, ect1, ecn_ce
                    for _ in 0..3 {
                        let Some((_, ue)) = read_varint(&payload[p..]) else { ok = false; break };
                        p += ue;
                    }
                    if !ok {
                        break;
                    }
                }
            }
            _ => break,
        }
    }

    out
}

fn read_varint(buf: &[u8]) -> Option<(u64, usize)> {
    let first = *buf.first()?;
    let len = 1usize << (first >> 6);
    if buf.len() < len {
        return None;
    }
    let mut val = (first & 0x3f) as u64;
    for &b in &buf[1..len] {
        val = (val << 8) | (b as u64);
    }
    Some((val, len))
}

#[cfg(test)]
pub(crate) mod test_helpers {
    use super::*;

    pub fn build_synthetic_initial(
        version: u32,
        dcid: &[u8],
        pn: u64,
        crypto_offset: usize,
        crypto_data: &[u8],
    ) -> Vec<u8> {
        let mut frame = Vec::new();
        frame.push(0x06);
        write_varint(&mut frame, crypto_offset as u64);
        write_varint(&mut frame, crypto_data.len() as u64);
        frame.extend_from_slice(crypto_data);
        while frame.len() < 32 {
            frame.push(0x00);
        }

        let pn_len = 2usize;
        let payload_len = pn_len + frame.len() + 16;

        let mut header = Vec::new();
        let pkt_type = if version == QUIC_V2 { 0x10 } else { 0x00 };
        let first_byte = 0x80 | 0x40 | pkt_type | ((pn_len - 1) as u8);
        header.push(first_byte);
        header.extend_from_slice(&version.to_be_bytes());
        header.push(dcid.len() as u8);
        header.extend_from_slice(dcid);
        header.push(0);
        write_varint(&mut header, 0);
        write_varint(&mut header, payload_len as u64);
        let pn_offset = header.len();
        let pn_be = pn.to_be_bytes();
        header.extend_from_slice(&pn_be[8 - pn_len..]);

        let (key, iv, hp_key) = derive_client_initial_keys(version, dcid).unwrap();
        let mut nonce = iv;
        for i in 0..8 {
            nonce[4 + i] ^= pn_be[i];
        }

        let cipher = Aes128Gcm::new_from_slice(&key).unwrap();
        let mut encrypted = frame;
        cipher
            .encrypt_in_place(Nonce::from_slice(&nonce), &header, &mut encrypted)
            .unwrap();

        let mut full = Vec::with_capacity(header.len() + encrypted.len());
        full.extend_from_slice(&header);
        full.extend_from_slice(&encrypted);

        let sample = full[pn_offset + 4..pn_offset + 20].to_vec();
        let hp_cipher = Aes128::new_from_slice(&hp_key).unwrap();
        let mut mask = aes::Block::clone_from_slice(&sample);
        hp_cipher.encrypt_block(&mut mask);

        full[0] ^= mask[0] & 0x0f;
        for i in 0..pn_len {
            full[pn_offset + i] ^= mask[1 + i];
        }
        full
    }

    fn write_varint(out: &mut Vec<u8>, v: u64) {
        if v < 64 {
            out.push(v as u8);
        } else if v < 16384 {
            let bytes = ((v as u16) | 0x4000).to_be_bytes();
            out.extend_from_slice(&bytes);
        } else {
            let bytes = ((v as u32) | 0x8000_0000).to_be_bytes();
            out.extend_from_slice(&bytes);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::test_helpers::build_synthetic_initial;
    use super::*;
    use crate::protocol::tls::test_helpers::build_client_hello_handshake;

    #[test]
    fn decrypts_quic_v1_and_v2_initial_and_reassembles_fragmented_sni() {
        let hs = build_client_hello_handshake(Some("DoH.Kursovaya.CV"), &["h3"]);
        let dcid = [0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff, 0x01, 0x02];

        let pkt_v1 = build_synthetic_initial(QUIC_V1, &dcid, 1, 0, &hs);
        let info = try_single_packet_sni(&pkt_v1).expect("should extract SNI from QUIC v1");
        assert_eq!(info.sni.as_deref(), Some("doh.kursovaya.cv"));
        assert_eq!(info.alpn, vec!["h3".to_string()]);
        assert!(!info.has_ech);

        let split = hs.len() / 2;
        let pkt_v2_a = build_synthetic_initial(QUIC_V2, &dcid, 0, 0, &hs[..split]);
        let pkt_v2_b = build_synthetic_initial(QUIC_V2, &dcid, 1, split, &hs[split..]);

        let mut reassembler = CryptoStreamReassembler::default();
        let d1 = extract_initial_crypto_from_datagram(&pkt_v2_a).unwrap();
        for (off, chunk) in d1.crypto_chunks {
            reassembler.push(off, &chunk, 16 * 1024);
        }
        assert_eq!(reassembler.try_parse_client_hello(), ClientHelloParseResult::Incomplete);

        let d2 = extract_initial_crypto_from_datagram(&pkt_v2_b).unwrap();
        for (off, chunk) in d2.crypto_chunks {
            reassembler.push(off, &chunk, 16 * 1024);
        }
        assert_eq!(
            reassembler.try_parse_client_hello(),
            ClientHelloParseResult::Parsed(ClientHelloInfo {
                sni: Some("doh.kursovaya.cv".to_string()),
                alpn: vec!["h3".to_string()],
                has_ech: false,
            })
        );
    }
}
