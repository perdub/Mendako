use std::collections::HashSet;
use std::io;
use std::net::{IpAddr, SocketAddr};
use std::pin::Pin;
use std::str::FromStr;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;
use std::task::{Context, Poll};
use std::time::{Duration, Instant};

use arc_swap::ArcSwap;
use bytes::BytesMut;
use socket2::{Domain, Protocol, Socket, TcpKeepalive, Type};
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt, ReadBuf};
use tokio::net::{TcpListener, TcpStream};
use tokio_util::sync::CancellationToken;
use tokio_util::task::TaskTracker;
use tracing::{debug, info, warn};

use crate::auth::ClientAuthStore;
use crate::config::{
    EdgeProtocol, ProxyProtocolMode, RouteDecision, RouteTargetMode, RouterTable,
};
use crate::connections::ConnectionRegistry;
use crate::ech::{ech_cover_fallback_target, parse_ech_extension};
use crate::handlers::proxy_proto::encode_proxy_protocol_header;
use crate::handlers::socks5::socks5_connect_domain;
use crate::mirror::{build_mirror_redirect_response, parse_mirror_host};
use crate::mitm::MitmRuntime;
use crate::protocol::http::{parse_http_head, HttpHeadParseResult};
use crate::protocol::tls::{parse_tls_record_client_hello, ClientHelloParseResult};
use crate::resolver::EdgeResolver;
use crate::telemetry::{TelemetryHub, TrafficEvent};

#[allow(clippy::too_many_arguments)]
pub fn spawn_tcp_listener(
    listen_addr: String,
    protocol: EdgeProtocol,
    router: Arc<ArcSwap<RouterTable>>,
    resolver: Arc<ArcSwap<EdgeResolver>>,
    auth: Arc<ClientAuthStore>,
    mitm: Arc<MitmRuntime>,
    connections: Arc<ConnectionRegistry>,
    telemetry: TelemetryHub,
    accept_tracker: TaskTracker,
    accept_cancel: CancellationToken,
    conn_tracker: TaskTracker,
    conn_cancel: CancellationToken,
) -> io::Result<()> {
    let std_listener = bind_tcp_socket(&listen_addr)?;
    let listener = TcpListener::from_std(std_listener)?;
    info!(listen = %listen_addr, ?protocol, "TCP ingress listener started");

    accept_tracker.spawn(async move {
        loop {
            tokio::select! {
                _ = accept_cancel.cancelled() => {
                    debug!(listen = %listen_addr, "TCP ingress listener stopping");
                    break;
                }
                accepted = listener.accept() => {
                    match accepted {
                        Ok((stream, peer_addr)) => {
                            let router = Arc::clone(&router);
                            let resolver = Arc::clone(&resolver);
                            let auth = Arc::clone(&auth);
                            let mitm = Arc::clone(&mitm);
                            let connections = Arc::clone(&connections);
                            let telemetry = telemetry.clone();
                            let active_cancel = conn_cancel.clone();
                            conn_tracker.spawn(async move {
                                handle_tcp_connection(
                                    stream,
                                    peer_addr,
                                    protocol,
                                    router,
                                    resolver,
                                    auth,
                                    mitm,
                                    connections,
                                    telemetry,
                                    active_cancel,
                                ).await;
                            });
                        }
                        Err(err) => {
                            warn!(listen = %listen_addr, error = %err, "TCP accept error");
                            tokio::time::sleep(Duration::from_millis(50)).await;
                        }
                    }
                }
            }
        }
    });

    Ok(())
}

pub fn bind_tcp_socket(listen_addr: &str) -> io::Result<std::net::TcpListener> {
    let sa = SocketAddr::from_str(listen_addr)
        .map_err(|e| io::Error::new(io::ErrorKind::InvalidInput, format!("Bad listen addr '{listen_addr}': {e}")))?;

    let domain = if sa.is_ipv6() {
        Domain::IPV6
    } else {
        Domain::IPV4
    };
    let sock = Socket::new(domain, Type::STREAM, Some(Protocol::TCP))?;
    sock.set_reuse_address(true)?;
    if sa.is_ipv6() && sa.ip().is_unspecified() {
        let _ = sock.set_only_v6(false);
    }
    sock.set_nonblocking(true)?;
    sock.bind(&sa.into())?;
    sock.listen(1024)?;
    Ok(sock.into())
}

pub async fn connect_tcp_with_options(
    target_addr: SocketAddr,
    outbound_bind: Option<&str>,
    connect_timeout: Duration,
    nodelay: bool,
    keepalive: bool,
) -> io::Result<TcpStream> {
    let tokio_sock = if target_addr.is_ipv6() {
        tokio::net::TcpSocket::new_v6()?
    } else {
        tokio::net::TcpSocket::new_v4()?
    };

    if let Some(bind_ip_raw) = outbound_bind.map(str::trim).filter(|s| !s.is_empty())
        && let Ok(bind_ip) = IpAddr::from_str(bind_ip_raw)
        && ((bind_ip.is_ipv6() && target_addr.is_ipv6())
            || (bind_ip.is_ipv4() && target_addr.is_ipv4()))
    {
        tokio_sock.bind(SocketAddr::new(bind_ip, 0))?;
    }

    let stream = tokio::time::timeout(connect_timeout, tokio_sock.connect(target_addr))
        .await
        .map_err(|_| io::Error::new(io::ErrorKind::TimedOut, "Upstream TCP connect timed out"))??;

    let _ = stream.set_nodelay(nodelay);
    if keepalive {
        let sock_ref = socket2::SockRef::from(&stream);
        let ka = TcpKeepalive::new()
            .with_time(Duration::from_secs(60))
            .with_interval(Duration::from_secs(15));
        let _ = sock_ref.set_tcp_keepalive(&ka);
    }

    Ok(stream)
}

pub async fn connect_tcp_happy_eyeballs(
    addrs: &[SocketAddr],
    outbound_bind: Option<&str>,
    connect_timeout: Duration,
) -> io::Result<TcpStream> {
    if addrs.is_empty() {
        return Err(io::Error::new(io::ErrorKind::NotConnected, "No upstream reachable"));
    }
    if addrs.len() == 1 {
        return connect_tcp_with_options(addrs[0], outbound_bind, connect_timeout, true, true).await;
    }

    const STAGGER: Duration = Duration::from_millis(150);
    let max_candidates = addrs.len().min(6);
    let bind_owned = outbound_bind.map(str::to_string);
    let mut join_set: tokio::task::JoinSet<io::Result<TcpStream>> = tokio::task::JoinSet::new();
    let mut next_idx = 0usize;
    let mut last_err: Option<io::Error> = None;

    // Launch primary address immediately.
    let first_addr = addrs[next_idx];
    next_idx += 1;
    let first_bind = bind_owned.clone();
    join_set.spawn(async move {
        connect_tcp_with_options(first_addr, first_bind.as_deref(), connect_timeout, true, true).await
    });

    let stagger_sleep = tokio::time::sleep(STAGGER);
    tokio::pin!(stagger_sleep);

    loop {
        if next_idx < max_candidates {
            tokio::select! {
                res = join_set.join_next() => {
                    match res {
                        Some(Ok(Ok(stream))) => {
                            join_set.abort_all();
                            return Ok(stream);
                        }
                        Some(Ok(Err(err))) => {
                            last_err = Some(err);
                            // Previous candidate failed fast; start next candidate immediately.
                            let addr = addrs[next_idx];
                            next_idx += 1;
                            let b = bind_owned.clone();
                            join_set.spawn(async move {
                                connect_tcp_with_options(addr, b.as_deref(), connect_timeout, true, true).await
                            });
                            stagger_sleep.as_mut().reset(tokio::time::Instant::now() + STAGGER);
                        }
                        Some(Err(join_err)) => {
                            last_err = Some(io::Error::other(join_err.to_string()));
                        }
                        None => break,
                    }
                }
                () = &mut stagger_sleep => {
                    let addr = addrs[next_idx];
                    next_idx += 1;
                    let b = bind_owned.clone();
                    join_set.spawn(async move {
                        connect_tcp_with_options(addr, b.as_deref(), connect_timeout, true, true).await
                    });
                    stagger_sleep.as_mut().reset(tokio::time::Instant::now() + STAGGER);
                }
            }
        } else {
            match join_set.join_next().await {
                Some(Ok(Ok(stream))) => {
                    join_set.abort_all();
                    return Ok(stream);
                }
                Some(Ok(Err(err))) => {
                    last_err = Some(err);
                }
                Some(Err(join_err)) => {
                    last_err = Some(io::Error::other(join_err.to_string()));
                }
                None => break,
            }
        }
    }

    Err(last_err.unwrap_or_else(|| io::Error::new(io::ErrorKind::NotConnected, "No upstream reachable")))
}

async fn handle_tcp_connection(
    mut client: TcpStream,
    peer_addr: SocketAddr,
    protocol: EdgeProtocol,
    router: Arc<ArcSwap<RouterTable>>,
    resolver: Arc<ArcSwap<EdgeResolver>>,
    auth: Arc<ClientAuthStore>,
    mitm: Arc<MitmRuntime>,
    connections: Arc<ConnectionRegistry>,
    telemetry: TelemetryHub,
    cancel: CancellationToken,
) {
    let _ = client.set_nodelay(true);
    let table = router.load_full();
    let max_conns = table.config.limits.max_tcp_conns;
    if max_conns > 0
        && telemetry.counters.active_tcp_conns.load(Ordering::Relaxed) >= max_conns as u64
    {
        telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
        return;
    }

    telemetry.counters.active_tcp_conns.fetch_add(1, Ordering::Relaxed);
    telemetry.counters.total_tcp_conns.fetch_add(1, Ordering::Relaxed);

    let handshake_timeout = Duration::from_millis(table.config.limits.handshake_timeout_ms.clamp(250, 15_000));
    let mut peek_buf = BytesMut::with_capacity(4096);

    let (server_name, is_acme_challenge, has_ech) = match peek_protocol_header(&mut client, protocol, handshake_timeout, &mut peek_buf).await {
        Some(res) => res,
        None => {
            telemetry.counters.active_tcp_conns.fetch_sub(1, Ordering::Relaxed);
            return;
        }
    };

    // Transparent L4 fallback (REALITY-style) for plain probes hitting our ECH public_name:
    // forward raw ClientHello directly to the real cover origin so it presents its real cert & signature.
    if protocol == EdgeProtocol::Tls && !is_acme_challenge {
        let ech_info = parse_ech_extension(&peek_buf);
        if let Some(cover_target) =
            ech_cover_fallback_target(&table.config.mitm, server_name.as_deref(), ech_info.as_ref())
        {
            let local_addr = client.local_addr().unwrap_or(peer_addr);
            let res = forward_to_target(
                &mut client,
                &peek_buf,
                peer_addr,
                local_addr,
                cover_target,
                RouteTargetMode::Direct,
                ProxyProtocolMode::None,
                None,
                server_name.as_deref(),
                443,
                Duration::from_secs(5),
                Duration::from_secs(300),
                false,
                &table.blocked_origin_ips,
                &resolver,
                &telemetry,
                &cancel,
                None,
            )
            .await;
            telemetry.record_event(TrafficEvent {
                protocol: protocol_label(protocol),
                client: peer_addr.to_string(),
                server_name,
                has_ech,
                target: cover_target.to_string(),
                rule: "ech_cover_fallback".to_string(),
                status: if res.is_ok() { "ok" } else { "error" },
            });
            telemetry.counters.active_tcp_conns.fetch_sub(1, Ordering::Relaxed);
            return;
        }

        // Full server-side ECH decryption: ONLY intercept when the incoming outer SNI
        // matches our configured `ech_public_name`. Otherwise browsers sending TLS 1.3
        // ECH GREASE (0xfe0d) to Kestrel (e.g. admin panel `dns.kursovaya.cv`) or plain
        // SNI routes would be mistakenly hijacked into the ECH acceptor.
        let matches_ech_public_name = table
            .config
            .mitm
            .ech_public_name
            .as_deref()
            .map(|p| p.trim().trim_end_matches('.'))
            .filter(|p| !p.is_empty())
            .zip(server_name.as_deref().map(|s| s.trim().trim_end_matches('.')))
            .is_some_and(|(pub_name, sni)| sni.eq_ignore_ascii_case(pub_name));

        if let Some(info) = ech_info.as_ref()
            && info.is_outer
            && matches_ech_public_name
            && table.config.mitm.ech_enabled
            && mitm.has_ech_keys()
        {
            let local_addr = client.local_addr().unwrap_or(peer_addr);
            let conn_entry = connections.register(
                protocol_label(protocol),
                peer_addr.to_string(),
                server_name.clone(),
                "ech_terminate".to_string(),
                "ech".to_string(),
                &cancel,
            );
            let res = tokio::select! {
                r = mitm.relay_ech_tcp(
                    client,
                    peek_buf.to_vec(),
                    peer_addr,
                    local_addr,
                    &auth,
                    &router,
                    &resolver,
                    &conn_entry.cancel,
                ) => r,
                _ = conn_entry.cancel.cancelled() => Err("killed by operator".to_string()),
            };
            connections.unregister(conn_entry.id);

            match res {
                Ok(outcome) => {
                    telemetry.record_event(TrafficEvent {
                        protocol: protocol_label(protocol),
                        client: peer_addr.to_string(),
                        server_name: outcome.inner_sni.or(server_name),
                        has_ech: true,
                        target: outcome.target,
                        rule: outcome.rule,
                        status: outcome.status,
                    });
                }
                Err(err) => {
                    warn!(%peer_addr, outer_sni = ?server_name, error = %err, "ECH relay failed");
                    telemetry.record_event(TrafficEvent {
                        protocol: protocol_label(protocol),
                        client: peer_addr.to_string(),
                        server_name,
                        has_ech: true,
                        target: "ech_error".to_string(),
                        rule: "ech_terminate".to_string(),
                        status: "ech_error",
                    });
                }
            }
            telemetry.counters.active_tcp_conns.fetch_sub(1, Ordering::Relaxed);
            return;
        }
    }

    // Fast-path HTTP 301 redirect for multi-label mirror shortcuts:
    // http://x.com.main.mirror.dns.kursovaya.cv/path -> https://x-com--main.dns.kursovaya.cv/path
    if protocol == EdgeProtocol::Http
        && !is_acme_challenge
        && let (Some(host), Some(suffix)) = (
            server_name.as_deref(),
            table.config.mitm.mirror_domain_suffix.as_deref(),
        )
        && let Some(mirror) = parse_mirror_host(host, suffix)
        && mirror.needs_redirect
    {
        let path_and_query = extract_http_request_target(&peek_buf).unwrap_or("/");
        let resp = build_mirror_redirect_response(&mirror.canonical_host, path_and_query);
        let _ = client.write_all(&resp).await;
        let _ = client.shutdown().await;
        telemetry.record_event(TrafficEvent {
            protocol: protocol_label(protocol),
            client: peer_addr.to_string(),
            server_name,
            has_ech,
            target: format!("https://{}{}", mirror.canonical_host, path_and_query),
            rule: "mirror_redirect".to_string(),
            status: "redirect_301",
        });
        telemetry.counters.active_tcp_conns.fetch_sub(1, Ordering::Relaxed);
        return;
    }

    let decision = table.resolve(protocol, server_name.as_deref(), is_acme_challenge);
    let local_addr = client.local_addr().unwrap_or(peer_addr);
    let empty_blocked: HashSet<IpAddr> = HashSet::new();

    match decision {
        RouteDecision::Drop => {
            telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
            telemetry.record_event(TrafficEvent {
                protocol: protocol_label(protocol),
                client: peer_addr.to_string(),
                server_name,
                has_ech,
                target: "drop".to_string(),
                rule: "drop".to_string(),
                status: "dropped",
            });
        }
        RouteDecision::Terminate {
            rule_name,
            target,
            host,
            port,
            outbound_bind,
            connect_timeout_secs,
            require_auth,
            ..
        } => {
            let target_str = target.clone().unwrap_or_else(|| format!("{host}:{port}"));
            if require_auth
                && !auth.is_authorized(
                    peer_addr.ip(),
                    local_addr.ip(),
                    local_addr.port(),
                    server_name.as_deref(),
                )
            {
                telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
                telemetry.record_event(TrafficEvent {
                    protocol: protocol_label(protocol),
                    client: peer_addr.to_string(),
                    server_name,
                    has_ech,
                    target: target_str,
                    rule: rule_name,
                    status: "unauthorized",
                });
                telemetry.counters.active_tcp_conns.fetch_sub(1, Ordering::Relaxed);
                return;
            }

            if !mitm.is_ready() {
                warn!(%peer_addr, sni = ?server_name, rule = %rule_name, "Terminate route matched but rama MITM relay is not ready");
                telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
                telemetry.record_event(TrafficEvent {
                    protocol: protocol_label(protocol),
                    client: peer_addr.to_string(),
                    server_name,
                    has_ech,
                    target: target_str,
                    rule: rule_name,
                    status: "mitm_unavailable",
                });
                telemetry.counters.active_tcp_conns.fetch_sub(1, Ordering::Relaxed);
                return;
            }

            let public_origin_only = target.is_none();
            let current_resolver = resolver.load_full();
            let connect_res = match current_resolver
                .resolve_target(&target_str, port, public_origin_only, &table.blocked_origin_ips)
                .await
            {
                Ok(addrs) => {
                    connect_tcp_happy_eyeballs(
                        &addrs,
                        outbound_bind.as_deref(),
                        Duration::from_secs(connect_timeout_secs),
                    )
                    .await
                }
                Err(e) => Err(io::Error::other(e.to_string())),
            };

            let conn_entry = connections.register(
                protocol_label(protocol),
                peer_addr.to_string(),
                server_name.clone(),
                rule_name.clone(),
                target_str.clone(),
                &cancel,
            );
            let status = match connect_res {
                Ok(upstream) => {
                    let origin_port = upstream.peer_addr().map(|addr| addr.port()).unwrap_or(port);
                    let relay_res = tokio::select! {
                        res = mitm.relay_to_origin(client, peek_buf.to_vec(), upstream,
                            server_name.as_deref().filter(|_| protocol == EdgeProtocol::Tls)
                                .map(|name| (current_resolver.as_ref(), name, origin_port))) => res,
                        _ = conn_entry.cancel.cancelled() => Err("killed by operator".to_string()),
                    };
                    match relay_res {
                        Ok(()) => "mitm_ok",
                        Err(err) => {
                            warn!(%peer_addr, sni = ?server_name, rule = %rule_name, error = %err, "rama MITM relay ended");
                            "mitm_error"
                        }
                    }
                }
                Err(err) => {
                    warn!(%peer_addr, sni = ?server_name, %target_str, error = %err, "Terminate upstream connect failed");
                    "error"
                }
            };
            connections.unregister(conn_entry.id);

            telemetry.record_event(TrafficEvent {
                protocol: protocol_label(protocol),
                client: peer_addr.to_string(),
                server_name,
                has_ech,
                target: target_str,
                rule: rule_name,
                status,
            });
        }
        RouteDecision::Kestrel => {
            let listeners = &table.config.listeners;
            let target_str = if protocol == EdgeProtocol::Http {
                &listeners.kestrel_http
            } else {
                &listeners.kestrel_https
            };

            let res = forward_to_target(
                &mut client,
                &peek_buf,
                peer_addr,
                local_addr,
                target_str,
                RouteTargetMode::Kestrel,
                listeners.kestrel_proxy_protocol,
                None,
                server_name.as_deref(),
                if protocol == EdgeProtocol::Http { 5080 } else { 5443 },
                Duration::from_secs(5),
                Duration::from_secs(3600),
                false,
                &empty_blocked,
                &resolver,
                &telemetry,
                &cancel,
                None,
            )
            .await;

            telemetry.record_event(TrafficEvent {
                protocol: protocol_label(protocol),
                client: peer_addr.to_string(),
                server_name,
                has_ech,
                target: target_str.to_string(),
                rule: "kestrel".to_string(),
                status: if res.is_ok() { "ok" } else { "error" },
            });
        }
        RouteDecision::Upstream {
            rule_name,
            target,
            mode,
            proxy_protocol,
            outbound_bind,
            connect_timeout_secs,
            idle_timeout_secs,
            require_auth,
        } => {
            if require_auth
                && !auth.is_authorized(
                    peer_addr.ip(),
                    local_addr.ip(),
                    local_addr.port(),
                    server_name.as_deref(),
                )
            {
                telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
                telemetry.record_event(TrafficEvent {
                    protocol: protocol_label(protocol),
                    client: peer_addr.to_string(),
                    server_name,
                    has_ech,
                    target,
                    rule: rule_name,
                    status: "unauthorized",
                });
                telemetry.counters.active_tcp_conns.fetch_sub(1, Ordering::Relaxed);
                return;
            }

            let conn_entry = connections.register(
                protocol_label(protocol),
                peer_addr.to_string(),
                server_name.clone(),
                rule_name.clone(),
                target.clone(),
                &cancel,
            );
            let default_port = if protocol == EdgeProtocol::Http { 80 } else { 443 };
            let res = forward_to_target(
                &mut client,
                &peek_buf,
                peer_addr,
                local_addr,
                &target,
                mode,
                proxy_protocol,
                outbound_bind.as_deref(),
                server_name.as_deref(),
                default_port,
                Duration::from_secs(connect_timeout_secs),
                Duration::from_secs(idle_timeout_secs),
                false,
                &table.blocked_origin_ips,
                &resolver,
                &telemetry,
                &cancel,
                Some(&conn_entry),
            )
            .await;
            connections.unregister(conn_entry.id);

            if let Err(err) = &res {
                warn!(%peer_addr, sni = ?server_name, %target, error = %err, "TCP upstream forward failed");
            }
            telemetry.record_event(TrafficEvent {
                protocol: protocol_label(protocol),
                client: peer_addr.to_string(),
                server_name,
                has_ech,
                target,
                rule: rule_name,
                status: if res.is_ok() { "ok" } else { "error" },
            });
        }
        RouteDecision::DynamicOrigin {
            rule_name,
            host,
            port,
            proxy_protocol,
            outbound_bind,
            connect_timeout_secs,
            idle_timeout_secs,
            require_auth,
        } => {
            let target_str = format!("{host}:{port}");
            if require_auth
                && !auth.is_authorized(
                    peer_addr.ip(),
                    local_addr.ip(),
                    local_addr.port(),
                    server_name.as_deref(),
                )
            {
                telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
                telemetry.record_event(TrafficEvent {
                    protocol: protocol_label(protocol),
                    client: peer_addr.to_string(),
                    server_name,
                    has_ech,
                    target: target_str,
                    rule: rule_name,
                    status: "unauthorized",
                });
                telemetry.counters.active_tcp_conns.fetch_sub(1, Ordering::Relaxed);
                return;
            }

            let conn_entry = connections.register(
                protocol_label(protocol),
                peer_addr.to_string(),
                server_name.clone(),
                rule_name.clone(),
                target_str.clone(),
                &cancel,
            );
            let res = forward_to_target(
                &mut client,
                &peek_buf,
                peer_addr,
                local_addr,
                &target_str,
                RouteTargetMode::Direct,
                proxy_protocol,
                outbound_bind.as_deref(),
                Some(&host),
                port,
                Duration::from_secs(connect_timeout_secs),
                Duration::from_secs(idle_timeout_secs),
                true,
                &table.blocked_origin_ips,
                &resolver,
                &telemetry,
                &conn_entry.cancel,
                Some(&conn_entry),
            )
            .await;
            connections.unregister(conn_entry.id);

            if let Err(err) = &res {
                warn!(%peer_addr, %host, port, error = %err, "TCP dynamic origin forward failed");
            }
            telemetry.record_event(TrafficEvent {
                protocol: protocol_label(protocol),
                client: peer_addr.to_string(),
                server_name,
                has_ech,
                target: target_str,
                rule: rule_name,
                status: if res.is_ok() { "ok" } else { "error" },
            });
        }
    }

    telemetry.counters.active_tcp_conns.fetch_sub(1, Ordering::Relaxed);
}

async fn peek_protocol_header(
    client: &mut TcpStream,
    protocol: EdgeProtocol,
    timeout: Duration,
    buf: &mut BytesMut,
) -> Option<(Option<String>, bool, bool)> {
    let deadline = tokio::time::Instant::now() + timeout;

    loop {
        let limit = if matches!(protocol, EdgeProtocol::Http) { 16 * 1024 } else { 128 * 1024 };
        if buf.len() >= limit {
            return Some((None, false, false));
        }

        let mut tmp = [0u8; 2048];
        let remaining = deadline.saturating_duration_since(tokio::time::Instant::now());
        if remaining.is_zero() {
            return Some((None, false, false));
        }

        match tokio::time::timeout(remaining, client.read(&mut tmp)).await {
            Ok(Ok(0)) | Ok(Err(_)) | Err(_) => {
                if buf.is_empty() {
                    return None;
                }
                return Some((None, false, false));
            }
            Ok(Ok(n)) => {
                buf.extend_from_slice(&tmp[..n]);
                match protocol {
                    EdgeProtocol::Http => match parse_http_head(buf) {
                        HttpHeadParseResult::Incomplete => continue,
                        HttpHeadParseResult::Invalid => return Some((None, false, false)),
                        HttpHeadParseResult::Parsed(info) => {
                            return Some((info.host, info.is_acme_challenge, false));
                        }
                    },
                    EdgeProtocol::Tls | EdgeProtocol::Quic => match parse_tls_record_client_hello(buf) {
                        ClientHelloParseResult::Incomplete => continue,
                        ClientHelloParseResult::Invalid => return Some((None, false, false)),
                        ClientHelloParseResult::Parsed(info) => {
                            return Some((info.sni, false, info.has_ech));
                        }
                    },
                }
            }
        }
    }
}

fn extract_http_request_target(buf: &[u8]) -> Option<&str> {
    let end = buf.iter().position(|&b| b == b'\r' || b == b'\n').unwrap_or(buf.len());
    let first_line = std::str::from_utf8(&buf[..end]).ok()?;
    let mut parts = first_line.split_whitespace();
    let _method = parts.next()?;
    parts.next()
}

#[allow(clippy::too_many_arguments)]
async fn forward_to_target(
    client: &mut TcpStream,
    initial_bytes: &[u8],
    peer_addr: SocketAddr,
    local_addr: SocketAddr,
    target: &str,
    mode: RouteTargetMode,
    proxy_protocol: ProxyProtocolMode,
    outbound_bind: Option<&str>,
    server_name: Option<&str>,
    default_port: u16,
    connect_timeout: Duration,
    idle_timeout: Duration,
    public_origin_only: bool,
    blocked_ips: &HashSet<IpAddr>,
    resolver: &Arc<ArcSwap<EdgeResolver>>,
    telemetry: &TelemetryHub,
    cancel: &CancellationToken,
    conn_entry: Option<&Arc<crate::connections::ActiveConnectionEntry>>,
) -> io::Result<()> {
    #[cfg(unix)]
    if let Some(uds_path) = target.strip_prefix("unix:") {
        let mut upstream = tokio::time::timeout(connect_timeout, tokio::net::UnixStream::connect(uds_path))
            .await
            .map_err(|_| io::Error::new(io::ErrorKind::TimedOut, "UDS connect timed out"))??;
        let pp_header = encode_proxy_protocol_header(proxy_protocol, peer_addr, local_addr);
        if !pp_header.is_empty() {
            upstream.write_all(&pp_header).await?;
        }
        if !initial_bytes.is_empty() {
            upstream.write_all(initial_bytes).await?;
        }
        if let Some(entry) = conn_entry {
            return pump_streams_with_entry(client, &mut upstream, idle_timeout, telemetry, entry)
                .await;
        }
        return pump_streams(client, &mut upstream, idle_timeout, telemetry, cancel).await;
    }

    let current_resolver = resolver.load_full();
    let addrs = current_resolver
        .resolve_target(target, default_port, public_origin_only, blocked_ips)
        .await
        .map_err(|e| io::Error::other(e.to_string()))?;

    let mut upstream = connect_tcp_happy_eyeballs(&addrs, outbound_bind, connect_timeout).await?;

    if mode == RouteTargetMode::Socks5 {
        let host = server_name.ok_or_else(|| {
            io::Error::new(io::ErrorKind::InvalidInput, "SOCKS5 route requires non-empty SNI/Host")
        })?;
        tokio::time::timeout(
            Duration::from_secs(30),
            socks5_connect_domain(&mut upstream, host, default_port),
        )
        .await
        .map_err(|_| io::Error::new(io::ErrorKind::TimedOut, "SOCKS5 handshake timed out"))??;
    }

    let pp_header = encode_proxy_protocol_header(proxy_protocol, peer_addr, local_addr);
    if !pp_header.is_empty() {
        upstream.write_all(&pp_header).await?;
    }

    if !initial_bytes.is_empty() {
        upstream.write_all(initial_bytes).await?;
    }

    if let Some(entry) = conn_entry {
        pump_streams_with_entry(client, &mut upstream, idle_timeout, telemetry, entry).await
    } else {
        pump_streams(client, &mut upstream, idle_timeout, telemetry, cancel).await
    }
}

struct IdleActivityTracker {
    origin: Instant,
    last_active_ms: AtomicU64,
    tx_bytes: AtomicU64,
    rx_bytes: AtomicU64,
}

impl IdleActivityTracker {
    fn new() -> Arc<Self> {
        Arc::new(Self {
            origin: Instant::now(),
            last_active_ms: AtomicU64::new(0),
            tx_bytes: AtomicU64::new(0),
            rx_bytes: AtomicU64::new(0),
        })
    }

    fn touch(&self) {
        self.last_active_ms
            .store(self.origin.elapsed().as_millis() as u64, Ordering::Relaxed);
    }

    fn idle_elapsed(&self) -> Duration {
        let now_ms = self.origin.elapsed().as_millis() as u64;
        let last = self.last_active_ms.load(Ordering::Relaxed);
        Duration::from_millis(now_ms.saturating_sub(last))
    }
}

struct IdleTrackingStream<S> {
    inner: S,
    tracker: Arc<IdleActivityTracker>,
    is_upstream: bool,
}

impl<S: AsyncRead + Unpin> AsyncRead for IdleTrackingStream<S> {
    fn poll_read(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        let before = buf.filled().len();
        let poll = Pin::new(&mut self.inner).poll_read(cx, buf);
        if matches!(&poll, Poll::Ready(Ok(()))) && buf.filled().len() > before {
            self.tracker.touch();
        }
        poll
    }
}

impl<S: AsyncWrite + Unpin> AsyncWrite for IdleTrackingStream<S> {
    fn poll_write(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &[u8],
    ) -> Poll<io::Result<usize>> {
        let poll = Pin::new(&mut self.inner).poll_write(cx, buf);
        if let Poll::Ready(Ok(n)) = &poll
            && *n > 0
        {
            self.tracker.touch();
            if self.is_upstream {
                self.tracker.tx_bytes.fetch_add(*n as u64, Ordering::Relaxed);
            } else {
                self.tracker.rx_bytes.fetch_add(*n as u64, Ordering::Relaxed);
            }
        }
        poll
    }

    fn poll_flush(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.inner).poll_flush(cx)
    }

    fn poll_shutdown(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.inner).poll_shutdown(cx)
    }
}

struct CountersFlushGuard<'a> {
    telemetry: &'a TelemetryHub,
    tracker: &'a IdleActivityTracker,
}

impl Drop for CountersFlushGuard<'_> {
    fn drop(&mut self) {
        let tx = self.tracker.tx_bytes.load(Ordering::Relaxed);
        let rx = self.tracker.rx_bytes.load(Ordering::Relaxed);
        if tx > 0 {
            self.telemetry.counters.bytes_tx.fetch_add(tx, Ordering::Relaxed);
        }
        if rx > 0 {
            self.telemetry.counters.bytes_rx.fetch_add(rx, Ordering::Relaxed);
        }
    }
}

pub async fn pump_streams<A, B>(
    a: &mut A,
    b: &mut B,
    idle_timeout: Duration,
    telemetry: &TelemetryHub,
    cancel: &CancellationToken,
) -> io::Result<()>
where
    A: AsyncRead + AsyncWrite + Unpin,
    B: AsyncRead + AsyncWrite + Unpin,
{
    let tracker = IdleActivityTracker::new();
    let _flush_guard = CountersFlushGuard {
        telemetry,
        tracker: &tracker,
    };
    let mut wrapped_a = IdleTrackingStream {
        inner: a,
        tracker: Arc::clone(&tracker),
        is_upstream: false,
    };
    let mut wrapped_b = IdleTrackingStream {
        inner: b,
        tracker: Arc::clone(&tracker),
        is_upstream: true,
    };

    let check_interval = (idle_timeout / 4).clamp(Duration::from_secs(1), Duration::from_secs(30));
    let mut ticker = tokio::time::interval(check_interval);
    ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);

    let copy_fut = tokio::io::copy_bidirectional(&mut wrapped_a, &mut wrapped_b);
    tokio::pin!(copy_fut);

    loop {
        tokio::select! {
            _ = cancel.cancelled() => return Ok(()),
            res = &mut copy_fut => {
                return res.map(|_| ());
            }
            _ = ticker.tick() => {
                if tracker.idle_elapsed() >= idle_timeout {
                    return Ok(());
                }
            }
        }
    }
}

/// Bidirectional TCP pump that actively enforces a live `ConnectionRegistry`
/// `DegradationProfile` (latency, jitter, bandwidth kbps, stall_after_bytes)
/// and updates `bytes_tx` / `bytes_rx` on the entry in real time.
pub async fn pump_streams_with_entry<A, B>(
    a: &mut A,
    b: &mut B,
    idle_timeout: Duration,
    telemetry: &TelemetryHub,
    entry: &Arc<crate::connections::ActiveConnectionEntry>,
) -> io::Result<()>
where
    A: AsyncRead + AsyncWrite + Unpin,
    B: AsyncRead + AsyncWrite + Unpin,
{
    let mut buf_a = vec![0u8; 8192];
    let mut buf_b = vec![0u8; 8192];
    let mut last_active = Instant::now();
    let check_interval = (idle_timeout / 4).clamp(Duration::from_millis(250), Duration::from_secs(15));
    let mut ticker = tokio::time::interval(check_interval);
    ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);

    let mut a_eof = false;
    let mut b_eof = false;

    while !(a_eof && b_eof) {
        tokio::select! {
            _ = entry.cancel.cancelled() => return Ok(()),
            res = a.read(&mut buf_a), if !a_eof => {
                let n = res?;
                if n == 0 {
                    a_eof = true;
                    let _ = b.shutdown().await;
                    continue;
                }
                last_active = Instant::now();
                entry.bytes_tx.fetch_add(n as u64, Ordering::Relaxed);
                telemetry.counters.bytes_tx.fetch_add(n as u64, Ordering::Relaxed);
                if !crate::connections::apply_degradation(entry, n).await {
                    return Ok(());
                }
                tokio::select! {
                    _ = entry.cancel.cancelled() => return Ok(()),
                    result = tokio::time::timeout(idle_timeout, b.write_all(&buf_a[..n])) => {
                        result.map_err(|_| io::Error::new(io::ErrorKind::TimedOut, "TCP write timed out"))??;
                    }
                }
            }
            res = b.read(&mut buf_b), if !b_eof => {
                let n = res?;
                if n == 0 {
                    b_eof = true;
                    let _ = a.shutdown().await;
                    continue;
                }
                last_active = Instant::now();
                entry.bytes_rx.fetch_add(n as u64, Ordering::Relaxed);
                telemetry.counters.bytes_rx.fetch_add(n as u64, Ordering::Relaxed);
                if !crate::connections::apply_degradation(entry, n).await {
                    return Ok(());
                }
                tokio::select! {
                    _ = entry.cancel.cancelled() => return Ok(()),
                    result = tokio::time::timeout(idle_timeout, a.write_all(&buf_b[..n])) => {
                        result.map_err(|_| io::Error::new(io::ErrorKind::TimedOut, "TCP write timed out"))??;
                    }
                }
            }
            _ = ticker.tick() => {
                if last_active.elapsed() >= idle_timeout {
                    return Ok(());
                }
            }
        }
    }
    Ok(())
}

#[cfg(test)]
mod degradation_tests {
    use super::*;
    use crate::connections::{ConnectionRegistry, DegradationProfile};
    use crate::telemetry::CallbackSink;

    #[tokio::test]
    async fn cancellation_interrupts_blocked_write() {
        let (telemetry, _rx) = TelemetryHub::new(CallbackSink {
            log_cb: None, event_cb: None, user_data: 0,
        });
        let parent = CancellationToken::new();
        let entry = ConnectionRegistry::new().register(
            "tls", "client".into(), None, "test".into(), "target".into(), &parent,
        );
        let (mut client, mut a) = tokio::io::duplex(128);
        let (_unread, mut b) = tokio::io::duplex(1);
        client.write_all(b"blocked").await.unwrap();
        let pump = pump_streams_with_entry(&mut a, &mut b, Duration::from_secs(30), &telemetry, &entry);
        tokio::pin!(pump);
        assert!(tokio::time::timeout(Duration::from_millis(30), &mut pump).await.is_err());
        entry.cancel.cancel();
        tokio::time::timeout(Duration::from_secs(1), pump).await.unwrap().unwrap();
    }

    #[tokio::test]
    async fn pump_streams_with_entry_enforces_latency_and_stall() {
        let (telemetry, _rx) = TelemetryHub::new(CallbackSink {
            log_cb: None,
            event_cb: None,
            user_data: 0,
        });
        let reg = ConnectionRegistry::new();
        let parent = CancellationToken::new();
        let entry = reg.register(
            "tls",
            "127.0.0.1:1".into(),
            Some("test.local".into()),
            "shaping".into(),
            "test.local:443".into(),
            &parent,
        );
        reg.set_degradation(
            entry.id,
            DegradationProfile {
                latency_ms: 40,
                stall_after_bytes: 6,
                ..Default::default()
            },
        );

        let (mut cli_a, mut srv_a) = tokio::io::duplex(1024);
        let (mut cli_b, mut srv_b) = tokio::io::duplex(1024);

        let entry_clone = Arc::clone(&entry);
        let pump_task = tokio::spawn(async move {
            pump_streams_with_entry(&mut srv_a, &mut srv_b, Duration::from_secs(5), &telemetry, &entry_clone)
                .await
        });

        let started = Instant::now();
        // 1. First 4 bytes (< stall_after_bytes=6): delayed by 40ms latency, then forwarded.
        cli_a.write_all(b"0123").await.unwrap();
        let mut out = [0u8; 16];
        let n1 = cli_b.read(&mut out).await.unwrap();
        assert_eq!(&out[..n1], b"0123");
        assert!(started.elapsed() >= Duration::from_millis(35));

        // 2. Next 4 bytes (total 8 >= stall_after_bytes=6): stalls/closes without forwarding.
        cli_a.write_all(b"4567").await.unwrap();
        let _ = pump_task.await.unwrap();
        assert_eq!(entry.bytes_tx.load(Ordering::Relaxed), 8);
        let n2 = cli_b.read(&mut out).await.unwrap_or(0);
        assert_eq!(n2, 0, "Connection must stall before forwarding past threshold");
    }
}

fn protocol_label(p: EdgeProtocol) -> &'static str {
    match p {
        EdgeProtocol::Http => "http",
        EdgeProtocol::Tls => "tls",
        EdgeProtocol::Quic => "quic",
    }
}
