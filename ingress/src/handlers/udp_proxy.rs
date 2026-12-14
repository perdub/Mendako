use std::collections::HashSet;
use std::io;
use std::net::{IpAddr, SocketAddr};
use std::str::FromStr;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

use arc_swap::ArcSwap;
use dashmap::DashMap;
use socket2::{Domain, Protocol, Socket, Type};
use tokio::net::UdpSocket;
use tokio_util::sync::CancellationToken;
use tokio_util::task::TaskTracker;
use tracing::{debug, info, warn};

use crate::config::{EdgeProtocol, RouteDecision, RouteTargetMode, RouterTable};
use crate::protocol::quic::{
    extract_initial_crypto_from_datagram, peek_initial_dcid, CryptoStreamReassembler,
};
use crate::protocol::tls::ClientHelloParseResult;
use crate::resolver::{build_blocked_ip_set, EdgeResolver};
use crate::telemetry::{TelemetryHub, TrafficEvent};

struct UdpNatSession {
    upstream_socket: Arc<UdpSocket>,
    last_active_ms: AtomicU64,
}

struct PendingQuicInitial {
    reassembler: CryptoStreamReassembler,
    buffered_datagrams: Vec<Vec<u8>>,
    created_at: Instant,
}

pub fn bind_udp_socket(listen_addr: &str) -> io::Result<std::net::UdpSocket> {
    let sa = SocketAddr::from_str(listen_addr)
        .map_err(|e| io::Error::new(io::ErrorKind::InvalidInput, format!("Bad UDP listen addr '{listen_addr}': {e}")))?;

    let domain = if sa.is_ipv6() { Domain::IPV6 } else { Domain::IPV4 };
    let sock = Socket::new(domain, Type::DGRAM, Some(Protocol::UDP))?;
    sock.set_reuse_address(true)?;
    if sa.is_ipv6() && sa.ip().is_unspecified() {
        let _ = sock.set_only_v6(false);
    }
    let _ = sock.set_recv_buffer_size(2 * 1024 * 1024);
    let _ = sock.set_send_buffer_size(2 * 1024 * 1024);
    sock.set_nonblocking(true)?;
    sock.bind(&sa.into())?;
    Ok(sock.into())
}

pub async fn bind_ephemeral_udp_for_target(
    target: SocketAddr,
    outbound_bind: Option<&str>,
) -> io::Result<UdpSocket> {
    let bind_ip = outbound_bind
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .and_then(|s| IpAddr::from_str(s).ok())
        .filter(|ip| (ip.is_ipv6() && target.is_ipv6()) || (ip.is_ipv4() && target.is_ipv4()))
        .unwrap_or_else(|| {
            if target.is_ipv6() {
                IpAddr::V6(std::net::Ipv6Addr::UNSPECIFIED)
            } else {
                IpAddr::V4(std::net::Ipv4Addr::UNSPECIFIED)
            }
        });

    let sock = UdpSocket::bind(SocketAddr::new(bind_ip, 0)).await?;
    sock.connect(target).await?;
    Ok(sock)
}

pub fn spawn_quic_listener(
    listen_addr: String,
    router: Arc<ArcSwap<RouterTable>>,
    resolver: Arc<ArcSwap<EdgeResolver>>,
    telemetry: TelemetryHub,
    tracker: TaskTracker,
    cancel: CancellationToken,
) -> io::Result<()> {
    let std_sock = bind_udp_socket(&listen_addr)?;
    let listener = Arc::new(UdpSocket::from_std(std_sock)?);
    info!(listen = %listen_addr, "QUIC/UDP ingress listener started");

    let sessions: Arc<DashMap<SocketAddr, Arc<UdpNatSession>>> = Arc::new(DashMap::new());
    let pending: Arc<DashMap<Vec<u8>, PendingQuicInitial>> = Arc::new(DashMap::new());
    let origin = Instant::now();

    // Sweeper task for incomplete QUIC Initial buffers (active sessions manage their own exact rule idle timeout)
    {
        let pending = Arc::clone(&pending);
        let sweep_cancel = cancel.clone();
        tracker.spawn(async move {
            let mut interval = tokio::time::interval(Duration::from_secs(15));
            loop {
                tokio::select! {
                    _ = sweep_cancel.cancelled() => break,
                    _ = interval.tick() => {
                        pending.retain(|_, entry| entry.created_at.elapsed() < Duration::from_secs(5));
                    }
                }
            }
        });
    }

    tracker.clone().spawn(async move {
        let mut buf = vec![0u8; 65535];
        loop {
            tokio::select! {
                _ = cancel.cancelled() => {
                    debug!(listen = %listen_addr, "QUIC/UDP ingress listener stopping");
                    break;
                }
                recv = listener.recv_from(&mut buf) => {
                    match recv {
                        Ok((len, client_addr)) => {
                            let now_ms = origin.elapsed().as_millis() as u64;
                            let existing_sock = sessions.get(&client_addr).map(|session| {
                                session.last_active_ms.store(now_ms, Ordering::Relaxed);
                                Arc::clone(&session.upstream_socket)
                            });
                            if let Some(sock) = existing_sock {
                                match sock.send(&buf[..len]).await {
                                    Ok(sent) => {
                                        telemetry.counters.bytes_tx.fetch_add(sent as u64, Ordering::Relaxed);
                                    }
                                    Err(err) => {
                                        debug!(%client_addr, error = %err, "QUIC UDP send error");
                                    }
                                }
                                continue;
                            }

                            let datagram = buf[..len].to_vec();
                            let router = Arc::clone(&router);
                            let resolver = Arc::clone(&resolver);
                            let telemetry = telemetry.clone();
                            let sessions = Arc::clone(&sessions);
                            let pending = Arc::clone(&pending);
                            let listener = Arc::clone(&listener);
                            let tracker_inner = tracker.clone();
                            let session_cancel = cancel.clone();

                            tracker.spawn(async move {
                                handle_new_quic_datagram(
                                    datagram,
                                    client_addr,
                                    now_ms,
                                    origin,
                                    listener,
                                    router,
                                    resolver,
                                    telemetry,
                                    sessions,
                                    pending,
                                    tracker_inner,
                                    session_cancel,
                                ).await;
                            });
                        }
                        Err(err) => {
                            warn!(listen = %listen_addr, error = %err, "QUIC/UDP recv error");
                            tokio::time::sleep(Duration::from_millis(20)).await;
                        }
                    }
                }
            }
        }
    });

    Ok(())
}

#[allow(clippy::too_many_arguments)]
async fn handle_new_quic_datagram(
    datagram: Vec<u8>,
    client_addr: SocketAddr,
    now_ms: u64,
    origin: Instant,
    listener: Arc<UdpSocket>,
    router: Arc<ArcSwap<RouterTable>>,
    resolver: Arc<ArcSwap<EdgeResolver>>,
    telemetry: TelemetryHub,
    sessions: Arc<DashMap<SocketAddr, Arc<UdpNatSession>>>,
    pending: Arc<DashMap<Vec<u8>, PendingQuicInitial>>,
    tracker: TaskTracker,
    cancel: CancellationToken,
) {
    let table = router.load_full();
    let cap = table.config.limits.quic_initial_buffer_cap.max(4096);
    let max_pending = table.config.limits.max_pending_quic_dcids.max(64);

    let (server_name, has_ech, datagrams_to_send): (Option<String>, bool, Vec<Vec<u8>>) =
        if let Some(init) = extract_initial_crypto_from_datagram(&datagram) {
            if !pending.contains_key(&init.dcid) && pending.len() >= max_pending {
                telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
                return;
            }

            let parse_res = {
                let mut entry = pending.entry(init.dcid.clone()).or_insert_with(|| PendingQuicInitial {
                    reassembler: CryptoStreamReassembler::default(),
                    buffered_datagrams: Vec::new(),
                    created_at: Instant::now(),
                });

                if entry.buffered_datagrams.len() < 8 {
                    entry.buffered_datagrams.push(datagram);
                }

                let mut push_ok = true;
                for (off, chunk) in &init.crypto_chunks {
                    if !entry.reassembler.push(*off, chunk, cap) {
                        push_ok = false;
                        break;
                    }
                }

                let res = entry.reassembler.try_parse_client_hello();
                if matches!(res, ClientHelloParseResult::Incomplete)
                    && push_ok
                    && entry.buffered_datagrams.len() < 4
                {
                    return;
                }
                res
            }; // `entry` RefMut is dropped here before calling `pending.remove`

            let completed = pending.remove(&init.dcid).map(|(_, v)| v.buffered_datagrams).unwrap_or_default();
            match parse_res {
                ClientHelloParseResult::Parsed(info) => (info.sni, info.has_ech, completed),
                _ => (None, false, completed),
            }
        } else if let Some(dcid) = peek_initial_dcid(&datagram)
            && let Some(mut existing) = pending.get_mut(&dcid)
        {
            if existing.buffered_datagrams.len() < 8 {
                existing.buffered_datagrams.push(datagram);
            }
            return;
        } else {
            (None, false, vec![datagram])
        };

    if datagrams_to_send.is_empty() {
        return;
    }

    if sessions.len() >= table.config.limits.max_udp_sessions {
        telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
        return;
    }

    let decision = table.resolve(EdgeProtocol::Quic, server_name.as_deref(), false);
    let (target_str, outbound_bind, rule_name, idle_timeout, public_origin_only) = match decision {
        RouteDecision::Drop => {
            telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
            telemetry.record_event(TrafficEvent {
                protocol: "quic",
                client: client_addr.to_string(),
                server_name,
                has_ech,
                target: "drop".to_string(),
                rule: "drop".to_string(),
                status: "dropped",
            });
            return;
        }
        RouteDecision::Kestrel => (
            table.config.listeners.kestrel_https.clone(),
            None,
            "kestrel".to_string(),
            Duration::from_secs(180),
            false,
        ),
        RouteDecision::Upstream {
            mode: RouteTargetMode::Socks5,
            rule_name,
            ..
        } => {
            // SOCKS5 (Tor / I2P) requires TCP; drop QUIC UDP so browser falls back to TLS over TCP
            telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
            telemetry.record_event(TrafficEvent {
                protocol: "quic",
                client: client_addr.to_string(),
                server_name,
                has_ech,
                target: "socks5-tcp-fallback".to_string(),
                rule: rule_name,
                status: "dropped",
            });
            return;
        }
        RouteDecision::Upstream {
            rule_name,
            target,
            outbound_bind,
            idle_timeout_secs,
            ..
        } => (
            target,
            outbound_bind,
            rule_name,
            Duration::from_secs(idle_timeout_secs.clamp(30, 86_400)),
            false,
        ),
        RouteDecision::DynamicOrigin {
            rule_name,
            host,
            port,
            outbound_bind,
            idle_timeout_secs,
            ..
        } => (
            format!("{host}:{port}"),
            outbound_bind,
            rule_name,
            Duration::from_secs(idle_timeout_secs.clamp(30, 86_400)),
            true,
        ),
    };

    if target_str.starts_with("unix:") {
        telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
        return;
    }

    let blocked_ips = if public_origin_only {
        build_blocked_ip_set(&table.config.blocked_origin_ips)
    } else {
        HashSet::new()
    };
    let current_resolver = resolver.load_full();
    let addrs = match current_resolver
        .resolve_target(&target_str, 443, public_origin_only, &blocked_ips)
        .await
    {
        Ok(list) => list,
        Err(err) => {
            debug!(%client_addr, %target_str, error = %err, "QUIC target DNS resolve failed");
            return;
        }
    };

    let Some(upstream_addr) = addrs.into_iter().next() else {
        return;
    };

    let upstream_sock = match bind_ephemeral_udp_for_target(upstream_addr, outbound_bind.as_deref()).await {
        Ok(s) => Arc::new(s),
        Err(err) => {
            debug!(%client_addr, %upstream_addr, error = %err, "QUIC upstream UDP bind failed");
            return;
        }
    };

    let session = Arc::new(UdpNatSession {
        upstream_socket: Arc::clone(&upstream_sock),
        last_active_ms: AtomicU64::new(now_ms),
    });

    if sessions.insert(client_addr, Arc::clone(&session)).is_none() {
        telemetry.counters.active_udp_sessions.fetch_add(1, Ordering::Relaxed);
    }
    telemetry.counters.total_udp_sessions.fetch_add(1, Ordering::Relaxed);

    telemetry.record_event(TrafficEvent {
        protocol: "quic",
        client: client_addr.to_string(),
        server_name,
        has_ech,
        target: target_str,
        rule: rule_name,
        status: "ok",
    });

    for pkt in datagrams_to_send {
        if let Ok(sent) = upstream_sock.send(&pkt).await {
            telemetry.counters.bytes_tx.fetch_add(sent as u64, Ordering::Relaxed);
        }
    }

    // Reverse reader loop: upstream UDP -> main listener -> client_addr
    tracker.spawn(async move {
        let mut rbuf = vec![0u8; 65535];
        let idle_ms = idle_timeout.as_millis() as u64;
        let mut idle_tick = tokio::time::interval(Duration::from_secs(15));
        idle_tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        idle_tick.tick().await;

        loop {
            tokio::select! {
                _ = cancel.cancelled() => break,
                _ = idle_tick.tick() => {
                    let now = origin.elapsed().as_millis() as u64;
                    let last = session.last_active_ms.load(Ordering::Relaxed);
                    if now.saturating_sub(last) >= idle_ms {
                        break;
                    }
                }
                recv = upstream_sock.recv(&mut rbuf) => {
                    match recv {
                        Ok(n) => {
                            let ts = origin.elapsed().as_millis() as u64;
                            session.last_active_ms.store(ts, Ordering::Relaxed);
                            if let Ok(sent) = listener.send_to(&rbuf[..n], client_addr).await {
                                telemetry.counters.bytes_rx.fetch_add(sent as u64, Ordering::Relaxed);
                            }
                        }
                        Err(_) => break,
                    }
                }
            }
        }

        if sessions.remove_if(&client_addr, |_, cur| Arc::ptr_eq(cur, &session)).is_some() {
            telemetry.counters.active_udp_sessions.fetch_sub(1, Ordering::Relaxed);
        }
    });
}
