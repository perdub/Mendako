use std::net::SocketAddr;

use crate::config::ProxyProtocolMode;

/// Encodes HAProxy PROXY protocol v1 or v2 header bytes for TCP streams,
/// normalizing IPv4-mapped IPv6 (`::ffff:x.x.x.x`) into pure IPv4.
pub fn encode_proxy_protocol_header(
    mode: ProxyProtocolMode,
    src: SocketAddr,
    dst: SocketAddr,
) -> Vec<u8> {
    if mode == ProxyProtocolMode::None {
        return Vec::new();
    }

    let canon_src = SocketAddr::new(src.ip().to_canonical(), src.port());
    let canon_dst = SocketAddr::new(dst.ip().to_canonical(), dst.port());

    match mode {
        ProxyProtocolMode::None => Vec::new(),
        ProxyProtocolMode::V1 => encode_v1(canon_src, canon_dst),
        ProxyProtocolMode::V2 => encode_v2(canon_src, canon_dst),
    }
}

fn encode_v1(src: SocketAddr, dst: SocketAddr) -> Vec<u8> {
    match (src, dst) {
        (SocketAddr::V4(s4), SocketAddr::V4(d4)) => {
            format!("PROXY TCP4 {} {} {} {}\r\n", s4.ip(), d4.ip(), s4.port(), d4.port()).into_bytes()
        }
        (SocketAddr::V6(s6), SocketAddr::V6(d6)) => {
            format!("PROXY TCP6 {} {} {} {}\r\n", s6.ip(), d6.ip(), s6.port(), d6.port()).into_bytes()
        }
        _ => b"PROXY UNKNOWN\r\n".to_vec(),
    }
}

fn encode_v2(src: SocketAddr, dst: SocketAddr) -> Vec<u8> {
    const SIG: [u8; 12] = [0x0d, 0x0a, 0x0d, 0x0a, 0x00, 0x0d, 0x0a, 0x51, 0x55, 0x49, 0x54, 0x0a];
    let mut buf = Vec::with_capacity(52);
    buf.extend_from_slice(&SIG);
    buf.push(0x21); // v2 + PROXY command

    match (src, dst) {
        (SocketAddr::V4(s4), SocketAddr::V4(d4)) => {
            buf.push(0x11); // AF_INET + STREAM
            buf.extend_from_slice(&12u16.to_be_bytes());
            buf.extend_from_slice(&s4.ip().octets());
            buf.extend_from_slice(&d4.ip().octets());
            buf.extend_from_slice(&s4.port().to_be_bytes());
            buf.extend_from_slice(&d4.port().to_be_bytes());
        }
        (SocketAddr::V6(s6), SocketAddr::V6(d6)) => {
            buf.push(0x21); // AF_INET6 + STREAM
            buf.extend_from_slice(&36u16.to_be_bytes());
            buf.extend_from_slice(&s6.ip().octets());
            buf.extend_from_slice(&d6.ip().octets());
            buf.extend_from_slice(&s6.port().to_be_bytes());
            buf.extend_from_slice(&d6.port().to_be_bytes());
        }
        _ => {
            buf.push(0x00); // AF_UNSPEC
            buf.extend_from_slice(&0u16.to_be_bytes());
        }
    }

    buf
}
