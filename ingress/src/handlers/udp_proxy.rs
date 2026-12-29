use std::collections::HashSet;
use std::io;
use std::net::{IpAddr, SocketAddr};
use std::str::FromStr;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use arc_swap::ArcSwap;
use dashmap::DashMap;
use socket2::{Domain, Protocol, Socket, Type};
use tokio::net::UdpSocket;
use tokio::sync::Notify;
use tokio_util::sync::CancellationToken;
use tokio_util::task::TaskTracker;
use tracing::{debug, info, warn};

use crate::auth::ClientAuthStore;
use crate::config::{EdgeProtocol, RouteDecision, RouteTargetMode, RouterTable};
use crate::mitm::MitmRuntime;
use crate::protocol::quic::{extract_initial_crypto_from_datagram, CryptoStreamReassembler};
use crate::protocol::tls::ClientHelloParseResult;
use crate::resolver::EdgeResolver;
use crate::telemetry::{TelemetryHub, TrafficEvent};

struct UdpNatSession {
    upstream_socket: Arc<UdpSocket>,
    last_active_ms: AtomicU64,
}

struct PendingClientState {
    upstream: Option<Arc<UdpSocket>>,
    queue: Vec<Vec<u8>>,
}

struct PendingClientSlot {
    state: Mutex<PendingClientState>,
    notify: Notify,
}

pub fn bind_udp_socket(listen_addr: &str) -> io::Result<std::net::UdpSocket> {
    let sa = SocketAddr::from_str(listen_addr)
        .map_err(|e| io::Error::new(io::ErrorKind::InvalidInput, format!("Bad UDP listen addr '{listen_addr}': {e}")))?;

    let domain = if sa.is_ipv6() { Domain::IPV6 } else { Domain::IPV4 };
    let sock = Socket::new(domain, Type::DGRAM, Some(Protocol::UDP))?;
    sock.set_reuse_address(true)?;
    #[cfg(unix)]
    let _ = sock.set_reuse_port(true);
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

#[allow(clippy::too_many_arguments)]
pub fn spawn_quic_listener(
    listen_addr: String,
    router: Arc<ArcSwap<RouterTable>>,
    resolver: Arc<ArcSwap<EdgeResolver>>,
    auth: Arc<ClientAuthStore>,
    mitm: Arc<MitmRuntime>,
    telemetry: TelemetryHub,
    accept_tracker: TaskTracker,
    accept_cancel: CancellationToken,
    conn_tracker: TaskTracker,
    conn_cancel: CancellationToken,
) -> io::Result<()> {
    let std_sock = bind_udp_socket(&listen_addr)?;
    enable_udp_pktinfo(&std_sock);
    let listener = Arc::new(UdpSocket::from_std(std_sock)?);
    let fallback_local = listener.local_addr().unwrap_or_else(|_| {
        SocketAddr::from_str(&listen_addr)
            .unwrap_or_else(|_| SocketAddr::from(([0, 0, 0, 0], 443)))
    });
    info!(listen = %listen_addr, "QUIC/UDP ingress listener started");

    let sessions: Arc<DashMap<(SocketAddr, IpAddr), Arc<UdpNatSession>>> = Arc::new(DashMap::new());
    let in_flight: Arc<DashMap<(SocketAddr, IpAddr), Arc<PendingClientSlot>>> = Arc::new(DashMap::new());
    let origin = Instant::now();

    accept_tracker.spawn(async move {
        let mut buf = vec![0u8; 4096];
        loop {
            tokio::select! {
                _ = accept_cancel.cancelled() => {
                    debug!(listen = %listen_addr, "QUIC/UDP ingress listener stopping");
                    break;
                }
                recv = recv_udp_with_dst(&listener, &mut buf, fallback_local) => {
                    match recv {
                        Ok((len, client_addr, local_dst_ip)) => {
                            let session_key = (client_addr, local_dst_ip);
                            let now_ms = origin.elapsed().as_millis() as u64;
                            let existing_sock = sessions.get(&session_key).map(|session| {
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

                            let existing_slot = in_flight.get(&session_key).map(|e| Arc::clone(e.value()));
                            if let Some(slot) = existing_slot {
                                let forward_sock = {
                                    let mut guard = slot.state.lock().unwrap_or_else(|p| p.into_inner());
                                    if let Some(ref sock) = guard.upstream {
                                        Some(Arc::clone(sock))
                                    } else {
                                        if guard.queue.len() < 32 {
                                            guard.queue.push(buf[..len].to_vec());
                                        }
                                        None
                                    }
                                };

                                if let Some(sock) = forward_sock {
                                    if let Ok(sent) = sock.send(&buf[..len]).await {
                                        telemetry.counters.bytes_tx.fetch_add(sent as u64, Ordering::Relaxed);
                                    }
                                } else {
                                    slot.notify.notify_one();
                                }
                                continue;
                            }

                            let table_snap = router.load();
                            let max_pending = table_snap.config.limits.max_pending_quic_dcids.max(64);
                            if in_flight.len() >= max_pending {
                                telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
                                continue;
                            }

                            let slot = Arc::new(PendingClientSlot {
                                state: Mutex::new(PendingClientState {
                                    upstream: None,
                                    queue: vec![buf[..len].to_vec()],
                                }),
                                notify: Notify::new(),
                            });
                            in_flight.insert(session_key, Arc::clone(&slot));

                            let router = Arc::clone(&router);
                            let resolver = Arc::clone(&resolver);
                            let auth = Arc::clone(&auth);
                            let mitm = Arc::clone(&mitm);
                            let telemetry = telemetry.clone();
                            let sessions = Arc::clone(&sessions);
                            let in_flight = Arc::clone(&in_flight);
                            let listener = Arc::clone(&listener);
                            let tracker_inner = conn_tracker.clone();
                            let session_cancel = conn_cancel.clone();
                            let local_port = fallback_local.port();

                            conn_tracker.spawn(async move {
                                handle_client_quic_handshake(
                                    slot,
                                    client_addr,
                                    local_dst_ip,
                                    local_port,
                                    now_ms,
                                    origin,
                                    listener,
                                    router,
                                    resolver,
                                    auth,
                                    mitm,
                                    telemetry,
                                    sessions,
                                    in_flight,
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
async fn handle_client_quic_handshake(
    slot: Arc<PendingClientSlot>,
    client_addr: SocketAddr,
    local_dst_ip: IpAddr,
    local_port: u16,
    now_ms: u64,
    origin: Instant,
    listener: Arc<UdpSocket>,
    router: Arc<ArcSwap<RouterTable>>,
    resolver: Arc<ArcSwap<EdgeResolver>>,
    auth: Arc<ClientAuthStore>,
    mitm: Arc<MitmRuntime>,
    telemetry: TelemetryHub,
    sessions: Arc<DashMap<(SocketAddr, IpAddr), Arc<UdpNatSession>>>,
    in_flight: Arc<DashMap<(SocketAddr, IpAddr), Arc<PendingClientSlot>>>,
    tracker: TaskTracker,
    cancel: CancellationToken,
) {
    let session_key = (client_addr, local_dst_ip);
    struct InFlightCleanup<'a> {
        map: &'a DashMap<(SocketAddr, IpAddr), Arc<PendingClientSlot>>,
        key: (SocketAddr, IpAddr),
    }
    impl Drop for InFlightCleanup<'_> {
        fn drop(&mut self) {
            self.map.remove(&self.key);
        }
    }
    let _cleanup = InFlightCleanup {
        map: &in_flight,
        key: session_key,
    };

    let table = router.load_full();
    let cap = table.config.limits.quic_initial_buffer_cap.max(4096);
    let handshake_timeout = Duration::from_millis(table.config.limits.handshake_timeout_ms.clamp(500, 10_000));
    let deadline = tokio::time::Instant::now() + handshake_timeout;

    let mut reassembler = CryptoStreamReassembler::default();
    let mut buffered_datagrams: Vec<Vec<u8>> = Vec::with_capacity(4);
    let mut parsed_info: Option<(Option<String>, bool)> = None;

    loop {
        let batch: Vec<Vec<u8>> = {
            let mut guard = slot.state.lock().unwrap_or_else(|p| p.into_inner());
            std::mem::take(&mut guard.queue)
        };

        for pkt in batch {
            if buffered_datagrams.len() < 32 {
                buffered_datagrams.push(pkt);
            }
            if let Some(pkt_ref) = buffered_datagrams.last()
                && let Some(init) = extract_initial_crypto_from_datagram(pkt_ref)
            {
                let mut push_ok = true;
                for (off, chunk) in &init.crypto_chunks {
                    if !reassembler.push(*off, chunk, cap) {
                        push_ok = false;
                        break;
                    }
                }

                match reassembler.try_parse_client_hello() {
                    ClientHelloParseResult::Parsed(info) => {
                        parsed_info = Some((info.sni, info.has_ech));
                        break;
                    }
                    ClientHelloParseResult::Invalid => {
                        parsed_info = Some((None, false));
                        break;
                    }
                    ClientHelloParseResult::Incomplete => {
                        if !push_ok || buffered_datagrams.len() >= 16 {
                            parsed_info = Some((None, false));
                            break;
                        }
                    }
                }
            } else if buffered_datagrams.len() == 1 {
                // Single non-QUIC-Initial UDP packet on port 443 -> evaluate right away.
                parsed_info = Some((None, false));
                break;
            }
        }

        if parsed_info.is_some() || buffered_datagrams.len() >= 16 {
            break;
        }

        let remaining = deadline.saturating_duration_since(tokio::time::Instant::now());
        if remaining.is_zero() {
            break;
        }

        tokio::select! {
            _ = cancel.cancelled() => return,
            _ = tokio::time::sleep(remaining) => break,
            _ = slot.notify.notified() => {}
        }
    }

    let (server_name, has_ech) = parsed_info.unwrap_or((None, false));

    if buffered_datagrams.is_empty() {
        return;
    }

    if sessions.len() >= table.config.limits.max_udp_sessions {
        telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
        return;
    }

    let decision = table.resolve(EdgeProtocol::Quic, server_name.as_deref(), false);
    let max_udp_idle = Duration::from_secs(table.config.limits.udp_idle_timeout_secs.clamp(15, 600));
    let (target_str, outbound_bind, rule_name, idle_timeout, public_origin_only, require_auth) = match decision {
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
        RouteDecision::Terminate {
            rule_name,
            target,
            host,
            port,
            idle_timeout_secs,
            require_auth,
            ..
        } => {
            if let Some(quic_mitm_addr) = mitm.quic_mitm_addr() {
                (
                    quic_mitm_addr.to_string(),
                    None,
                    format!("quic_mitm:{rule_name}"),
                    Duration::from_secs(idle_timeout_secs.clamp(15, 86_400)).min(max_udp_idle),
                    false,
                    require_auth,
                )
            } else {
                telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
                telemetry.record_event(TrafficEvent {
                    protocol: "quic",
                    client: client_addr.to_string(),
                    server_name,
                    has_ech,
                    target: target.unwrap_or_else(|| format!("{host}:{port}")),
                    rule: rule_name,
                    status: "terminate_unavailable",
                });
                return;
            }
        }
        RouteDecision::Kestrel => {
            // Kestrel behind ingress serves HTTP/1.1+HTTP/2 on TCP; drop QUIC UDP so browser uses TCP :443 cleanly
            telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
            telemetry.record_event(TrafficEvent {
                protocol: "quic",
                client: client_addr.to_string(),
                server_name,
                has_ech,
                target: "kestrel-tcp-fallback".to_string(),
                rule: "kestrel".to_string(),
                status: "dropped",
            });
            return;
        }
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
            require_auth,
            ..
        } => (
            target,
            outbound_bind,
            rule_name,
            Duration::from_secs(idle_timeout_secs.clamp(15, 86_400)).min(max_udp_idle),
            false,
            require_auth,
        ),
        RouteDecision::DynamicOrigin {
            rule_name,
            host,
            port,
            outbound_bind,
            idle_timeout_secs,
            require_auth,
            ..
        } => (
            format!("{host}:{port}"),
            outbound_bind,
            rule_name,
            Duration::from_secs(idle_timeout_secs.clamp(15, 86_400)).min(max_udp_idle),
            true,
            require_auth,
        ),
    };

    if require_auth
        && !auth.is_authorized(
            client_addr.ip(),
            local_dst_ip,
            local_port,
            server_name.as_deref(),
        )
    {
        telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
        telemetry.record_event(TrafficEvent {
            protocol: "quic",
            client: client_addr.to_string(),
            server_name,
            has_ech,
            target: target_str,
            rule: rule_name,
            status: "unauthorized",
        });
        return;
    }

    if target_str.starts_with("unix:") {
        telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
        return;
    }

    let empty_blocked: HashSet<IpAddr> = HashSet::new();
    let blocked_ref = if public_origin_only {
        &*table.blocked_origin_ips
    } else {
        &empty_blocked
    };
    let current_resolver = resolver.load_full();
    let addrs = match current_resolver
        .resolve_target(&target_str, 443, public_origin_only, blocked_ref)
        .await
    {
        Ok(list) => list,
        Err(err) => {
            debug!(%client_addr, %target_str, error = %err, "QUIC target DNS resolve failed");
            return;
        }
    };

    let mut upstream_sock_opt: Option<UdpSocket> = None;
    let mut last_err = None;
    for candidate in addrs {
        match bind_ephemeral_udp_for_target(candidate, outbound_bind.as_deref()).await {
            Ok(s) => {
                upstream_sock_opt = Some(s);
                break;
            }
            Err(err) => {
                last_err = Some(err);
            }
        }
    }

    let Some(upstream_sock_raw) = upstream_sock_opt else {
        if let Some(err) = last_err {
            debug!(%client_addr, %target_str, error = %err, "QUIC upstream UDP bind failed");
        }
        return;
    };
    let upstream_sock = Arc::new(upstream_sock_raw);

    // Send initial buffered datagrams BEFORE publishing session into `sessions` so
    // fast-path packets never overtake the QUIC Initial ClientHello.
    for pkt in &buffered_datagrams {
        if let Ok(sent) = upstream_sock.send(pkt).await {
            telemetry.counters.bytes_tx.fetch_add(sent as u64, Ordering::Relaxed);
        }
    }

    let trailing_pkts: Vec<Vec<u8>> = {
        let mut guard = slot.state.lock().unwrap_or_else(|p| p.into_inner());
        let drained = std::mem::take(&mut guard.queue);
        guard.upstream = Some(Arc::clone(&upstream_sock));
        drained
    };
    for pkt in &trailing_pkts {
        if let Ok(sent) = upstream_sock.send(pkt).await {
            telemetry.counters.bytes_tx.fetch_add(sent as u64, Ordering::Relaxed);
        }
    }

    let session = Arc::new(UdpNatSession {
        upstream_socket: Arc::clone(&upstream_sock),
        last_active_ms: AtomicU64::new(now_ms),
    });

    if sessions.insert(session_key, Arc::clone(&session)).is_none() {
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

    // Reverse reader loop: upstream UDP -> main listener (preserving original local_dst_ip) -> client_addr
    tracker.spawn(async move {
        let mut rbuf = vec![0u8; 4096];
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
                            if let Ok(sent) = send_udp_with_src(&listener, &rbuf[..n], client_addr, local_dst_ip).await {
                                telemetry.counters.bytes_rx.fetch_add(sent as u64, Ordering::Relaxed);
                            }
                        }
                        Err(_) => break,
                    }
                }
            }
        }

        if sessions.remove_if(&session_key, |_, cur| Arc::ptr_eq(cur, &session)).is_some() {
            telemetry.counters.active_udp_sessions.fetch_sub(1, Ordering::Relaxed);
        }
    });
}

pub(crate) async fn send_udp_with_src(
    socket: &UdpSocket,
    payload: &[u8],
    peer_addr: SocketAddr,
    src_ip: IpAddr,
) -> io::Result<usize> {
    #[cfg(unix)]
    {
        if !src_ip.is_unspecified() && !matches!(peer_addr, SocketAddr::V6(v6) if v6.ip().to_ipv4_mapped().is_some()) && src_ip.is_ipv6() && peer_addr.is_ipv6() {
            use std::os::fd::AsRawFd;
            use tokio::io::Interest;

            match socket
                .async_io(Interest::WRITABLE, || {
                    send_to_pktinfo_v6(socket.as_raw_fd(), payload, peer_addr, src_ip)
                })
                .await
            {
                Ok(n) => return Ok(n),
                Err(e) if e.raw_os_error() == Some(libc::EINVAL) || e.raw_os_error() == Some(libc::EOPNOTSUPP) => {}
                Err(e) => return Err(e),
            }
        }
    }

    #[cfg(not(unix))]
    let _ = src_ip;

    socket.send_to(payload, peer_addr).await
}

#[cfg(unix)]
fn send_to_pktinfo_v6(
    fd: std::os::fd::RawFd,
    payload: &[u8],
    peer_addr: SocketAddr,
    src_ip: IpAddr,
) -> io::Result<usize> {
    let (SocketAddr::V6(peer_v6), IpAddr::V6(src_v6)) = (peer_addr, src_ip) else {
        return Err(io::Error::from_raw_os_error(libc::EINVAL));
    };

    let mut sin6: libc::sockaddr_in6 = unsafe { std::mem::zeroed() };
    sin6.sin6_family = libc::AF_INET6 as _;
    sin6.sin6_port = peer_v6.port().to_be();
    sin6.sin6_flowinfo = peer_v6.flowinfo();
    sin6.sin6_addr = libc::in6_addr {
        s6_addr: peer_v6.ip().octets(),
    };
    sin6.sin6_scope_id = peer_v6.scope_id();

    let pktinfo = libc::in6_pktinfo {
        ipi6_addr: libc::in6_addr {
            s6_addr: src_v6.octets(),
        },
        ipi6_ifindex: 0,
    };

    #[repr(C)]
    struct AlignedCtrl {
        _align: [libc::cmsghdr; 0],
        buf: [u8; 64],
    }

    let cmsg_len = unsafe { libc::CMSG_LEN(std::mem::size_of::<libc::in6_pktinfo>() as _) };
    let cmsg_space = unsafe { libc::CMSG_SPACE(std::mem::size_of::<libc::in6_pktinfo>() as _) };
    let mut ctrl = AlignedCtrl {
        _align: [],
        buf: [0u8; 64],
    };

    let mut iov = libc::iovec {
        iov_base: payload.as_ptr().cast_mut().cast(),
        iov_len: payload.len(),
    };

    let mut msg: libc::msghdr = unsafe { std::mem::zeroed() };
    msg.msg_name = (&raw mut sin6).cast();
    msg.msg_namelen = std::mem::size_of::<libc::sockaddr_in6>() as _;
    msg.msg_iov = &raw mut iov;
    msg.msg_iovlen = 1;
    msg.msg_control = ctrl.buf.as_mut_ptr().cast();
    msg.msg_controllen = cmsg_space as _;

    unsafe {
        let cmsg = libc::CMSG_FIRSTHDR(&raw const msg);
        if cmsg.is_null() {
            return Err(io::Error::from_raw_os_error(libc::EINVAL));
        }
        (*cmsg).cmsg_level = libc::IPPROTO_IPV6;
        (*cmsg).cmsg_type = libc::IPV6_PKTINFO;
        (*cmsg).cmsg_len = cmsg_len as _;
        let data = libc::CMSG_DATA(cmsg);
        std::ptr::write_unaligned(data.cast::<libc::in6_pktinfo>(), pktinfo);
    }

    let sent = unsafe { libc::sendmsg(fd, &raw const msg, 0) };
    if sent < 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(sent as usize)
    }
}

pub(crate) fn enable_udp_pktinfo(std_sock: &std::net::UdpSocket) {
    #[cfg(unix)]
    {
        use std::os::fd::AsRawFd;
        let fd = std_sock.as_raw_fd();
        let on: libc::c_int = 1;
        unsafe {
            let _ = libc::setsockopt(
                fd,
                libc::IPPROTO_IP,
                libc::IP_PKTINFO,
                (&raw const on).cast(),
                std::mem::size_of::<libc::c_int>() as libc::socklen_t,
            );
            let _ = libc::setsockopt(
                fd,
                libc::IPPROTO_IPV6,
                libc::IPV6_RECVPKTINFO,
                (&raw const on).cast(),
                std::mem::size_of::<libc::c_int>() as libc::socklen_t,
            );
        }
    }
    #[cfg(not(unix))]
    {
        let _ = std_sock;
    }
}

pub(crate) async fn recv_udp_with_dst(
    socket: &UdpSocket,
    buf: &mut [u8],
    fallback_local: SocketAddr,
) -> io::Result<(usize, SocketAddr, IpAddr)> {
    #[cfg(unix)]
    {
        use std::os::fd::AsRawFd;
        use tokio::io::Interest;

        socket
            .async_io(Interest::READABLE, || {
                recv_from_pktinfo_raw(socket.as_raw_fd(), buf, fallback_local.ip())
            })
            .await
    }
    #[cfg(not(unix))]
    {
        let (len, peer) = socket.recv_from(buf).await?;
        Ok((len, peer, fallback_local.ip()))
    }
}

#[cfg(unix)]
fn recv_from_pktinfo_raw(
    fd: std::os::fd::RawFd,
    buf: &mut [u8],
    fallback_ip: IpAddr,
) -> io::Result<(usize, SocketAddr, IpAddr)> {
    #[repr(C)]
    struct AlignedCmsg {
        _align: [libc::cmsghdr; 0],
        buf: [u8; 128],
    }

    let mut iov = libc::iovec {
        iov_base: buf.as_mut_ptr().cast(),
        iov_len: buf.len(),
    };
    let mut peer_storage: libc::sockaddr_storage = unsafe { std::mem::zeroed() };
    let mut cmsg_buf = AlignedCmsg {
        _align: [],
        buf: [0u8; 128],
    };

    let mut msg: libc::msghdr = unsafe { std::mem::zeroed() };
    msg.msg_name = (&raw mut peer_storage).cast();
    msg.msg_namelen = std::mem::size_of::<libc::sockaddr_storage>() as libc::socklen_t;
    msg.msg_iov = &raw mut iov;
    msg.msg_iovlen = 1;
    msg.msg_control = cmsg_buf.buf.as_mut_ptr().cast();
    msg.msg_controllen = cmsg_buf.buf.len() as _;

    let n = unsafe { libc::recvmsg(fd, &raw mut msg, 0) };
    if n < 0 {
        return Err(io::Error::last_os_error());
    }

    let peer_addr = sockaddr_storage_to_socket_addr(&peer_storage, msg.msg_namelen)
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "Unsupported peer sockaddr family"))?;

    let mut dst_ip = fallback_ip;
    let mut cmsg_ptr = unsafe { libc::CMSG_FIRSTHDR(&raw const msg) };
    while !cmsg_ptr.is_null() {
        let cmsg = unsafe { *cmsg_ptr };
        if cmsg.cmsg_level == libc::IPPROTO_IPV6 && cmsg.cmsg_type == libc::IPV6_PKTINFO {
            let data = unsafe { libc::CMSG_DATA(cmsg_ptr) };
            let info = unsafe { std::ptr::read_unaligned(data.cast::<libc::in6_pktinfo>()) };
            dst_ip = IpAddr::V6(std::net::Ipv6Addr::from(info.ipi6_addr.s6_addr)).to_canonical();
            break;
        }
        if cmsg.cmsg_level == libc::IPPROTO_IP && cmsg.cmsg_type == libc::IP_PKTINFO {
            let data = unsafe { libc::CMSG_DATA(cmsg_ptr) };
            let info = unsafe { std::ptr::read_unaligned(data.cast::<libc::in_pktinfo>()) };
            dst_ip = IpAddr::V4(std::net::Ipv4Addr::from(u32::from_be(info.ipi_addr.s_addr)));
            break;
        }
        cmsg_ptr = unsafe { libc::CMSG_NXTHDR(&raw const msg, cmsg_ptr) };
    }

    Ok((n as usize, peer_addr, dst_ip))
}

#[cfg(unix)]
fn sockaddr_storage_to_socket_addr(
    storage: &libc::sockaddr_storage,
    len: libc::socklen_t,
) -> Option<SocketAddr> {
    let family = storage.ss_family as libc::c_int;
    if family == libc::AF_INET && (len as usize) >= std::mem::size_of::<libc::sockaddr_in>() {
        let sin = unsafe { std::ptr::read_unaligned((storage as *const libc::sockaddr_storage).cast::<libc::sockaddr_in>()) };
        let ip = std::net::Ipv4Addr::from(u32::from_be(sin.sin_addr.s_addr));
        let port = u16::from_be(sin.sin_port);
        return Some(SocketAddr::new(IpAddr::V4(ip), port));
    }
    if family == libc::AF_INET6 && (len as usize) >= std::mem::size_of::<libc::sockaddr_in6>() {
        let sin6 = unsafe { std::ptr::read_unaligned((storage as *const libc::sockaddr_storage).cast::<libc::sockaddr_in6>()) };
        let ip = std::net::Ipv6Addr::from(sin6.sin6_addr.s6_addr);
        let port = u16::from_be(sin6.sin6_port);
        return Some(SocketAddr::new(IpAddr::V6(ip), port));
    }
    None
}
