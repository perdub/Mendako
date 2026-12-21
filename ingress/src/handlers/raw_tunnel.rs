use std::collections::{HashMap, HashSet};
use std::io;
use std::net::{IpAddr, SocketAddr};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use arc_swap::ArcSwap;
use dashmap::DashMap;
use tokio::io::AsyncWriteExt;
use tokio::net::{TcpListener, UdpSocket};
use tokio_util::sync::CancellationToken;
use tokio_util::task::TaskTracker;
use tracing::{debug, info, warn};

use crate::config::{LimitsConfig, RawTunnelConfig, TunnelProtocol};
use crate::handlers::proxy_proto::encode_proxy_protocol_header;
use crate::handlers::tcp_proxy::{bind_tcp_socket, connect_tcp_with_options, pump_streams};
use crate::handlers::udp_proxy::{
    bind_ephemeral_udp_for_target, bind_udp_socket, enable_udp_pktinfo, recv_udp_with_dst, send_udp_with_src,
};
use crate::resolver::{split_host_port, EdgeResolver};
use crate::telemetry::TelemetryHub;

struct RunningTunnel {
    config: RawTunnelConfig,
    cancel: CancellationToken,
    tracker: TaskTracker,
}

#[derive(Default)]
pub struct TunnelManager {
    running: HashMap<String, RunningTunnel>,
}

impl TunnelManager {
    pub async fn reconcile(
        &mut self,
        desired: &[RawTunnelConfig],
        limits: &LimitsConfig,
        resolver: &Arc<ArcSwap<EdgeResolver>>,
        telemetry: &TelemetryHub,
        root_cancel: &CancellationToken,
    ) -> Result<(), String> {
        let mut desired_map: HashMap<String, RawTunnelConfig> = HashMap::new();
        for item in desired.iter().filter(|t| t.enabled && !t.listen.trim().is_empty() && !t.target.trim().is_empty()) {
            let key = if item.id.is_empty() {
                format!("{:?}:{}:{}", item.protocol, item.listen, item.target)
            } else {
                item.id.clone()
            };
            desired_map.insert(key, item.clone());
        }

        // Stop removed or changed tunnels and wait for sockets to close before rebinding
        let existing_keys: Vec<String> = self.running.keys().cloned().collect();
        let mut stopped = Vec::new();
        for key in existing_keys {
            let stop_it = match desired_map.get(&key) {
                Some(next_cfg) => self.running[&key].config != *next_cfg,
                None => true,
            };
            if stop_it && let Some(prev) = self.running.remove(&key) {
                info!(tunnel = %prev.config.name, listen = %prev.config.listen, "Stopping raw tunnel");
                prev.cancel.cancel();
                prev.tracker.close();
                stopped.push(prev.tracker);
            }
        }
        for tracker in stopped {
            let _ = tokio::time::timeout(Duration::from_secs(2), tracker.wait()).await;
        }

        // Start new or changed tunnels
        for (key, cfg) in desired_map {
            if self.running.contains_key(&key) {
                continue;
            }
            let child_cancel = root_cancel.child_token();
            let child_tracker = TaskTracker::new();
            start_tunnel(&cfg, limits, resolver, telemetry, &child_tracker, &child_cancel).await?;
            self.running.insert(
                key,
                RunningTunnel {
                    config: cfg,
                    cancel: child_cancel,
                    tracker: child_tracker,
                },
            );
        }

        telemetry
            .counters
            .active_tunnels
            .store(self.running.len() as u64, Ordering::Relaxed);
        Ok(())
    }

    pub async fn stop_all(&mut self, telemetry: &TelemetryHub) {
        let mut trackers = Vec::new();
        for (_, running) in self.running.drain() {
            running.cancel.cancel();
            running.tracker.close();
            trackers.push(running.tracker);
        }
        for tracker in trackers {
            let _ = tokio::time::timeout(Duration::from_secs(2), tracker.wait()).await;
        }
        telemetry.counters.active_tunnels.store(0, Ordering::Relaxed);
    }
}

async fn start_tunnel(
    cfg: &RawTunnelConfig,
    limits: &LimitsConfig,
    resolver: &Arc<ArcSwap<EdgeResolver>>,
    telemetry: &TelemetryHub,
    tracker: &TaskTracker,
    cancel: &CancellationToken,
) -> Result<(), String> {
    if matches!(cfg.protocol, TunnelProtocol::Tcp | TunnelProtocol::Both)
        && let Err(e) = spawn_tcp_tunnel(
            cfg.clone(),
            limits.clone(),
            Arc::clone(resolver),
            telemetry.clone(),
            tracker.clone(),
            cancel.clone(),
        )
    {
        cancel.cancel();
        tracker.close();
        let _ = tokio::time::timeout(Duration::from_secs(1), tracker.wait()).await;
        return Err(format!("Failed starting TCP tunnel '{}' on {}: {e}", cfg.name, cfg.listen));
    }

    if matches!(cfg.protocol, TunnelProtocol::Udp | TunnelProtocol::Both)
        && let Err(e) = spawn_udp_tunnel(
            cfg.clone(),
            limits.clone(),
            Arc::clone(resolver),
            telemetry.clone(),
            tracker.clone(),
            cancel.clone(),
        )
    {
        cancel.cancel();
        tracker.close();
        let _ = tokio::time::timeout(Duration::from_secs(1), tracker.wait()).await;
        return Err(format!("Failed starting UDP tunnel '{}' on {}: {e}", cfg.name, cfg.listen));
    }

    info!(
        tunnel = %cfg.name,
        protocol = ?cfg.protocol,
        listen = %cfg.listen,
        target = %cfg.target,
        outbound_bind = ?cfg.outbound_bind,
        "Raw tunnel started"
    );
    Ok(())
}

fn spawn_tcp_tunnel(
    cfg: RawTunnelConfig,
    limits: LimitsConfig,
    resolver: Arc<ArcSwap<EdgeResolver>>,
    telemetry: TelemetryHub,
    tracker: TaskTracker,
    cancel: CancellationToken,
) -> io::Result<()> {
    let std_listener = bind_tcp_socket(&cfg.listen)?;
    let listener = TcpListener::from_std(std_listener)?;

    tracker.clone().spawn(async move {
        loop {
            tokio::select! {
                _ = cancel.cancelled() => break,
                accepted = listener.accept() => {
                    match accepted {
                        Ok((mut client, peer_addr)) => {
                            if limits.max_tcp_conns > 0
                                && telemetry.counters.active_tcp_conns.load(Ordering::Relaxed) >= limits.max_tcp_conns as u64
                            {
                                telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
                                continue;
                            }

                            let cfg = cfg.clone();
                            let resolver = Arc::clone(&resolver);
                            let telemetry = telemetry.clone();
                            let conn_cancel = cancel.clone();
                            tracker.spawn(async move {
                                let _ = client.set_nodelay(cfg.tcp_nodelay);
                                let local_addr = client.local_addr().unwrap_or(peer_addr);
                                telemetry.counters.active_tcp_conns.fetch_add(1, Ordering::Relaxed);
                                telemetry.counters.total_tcp_conns.fetch_add(1, Ordering::Relaxed);

                                let default_port = split_host_port(&cfg.listen, 0)
                                    .map(|(_, p)| p)
                                    .unwrap_or(0);
                                let empty_blocked: HashSet<IpAddr> = HashSet::new();
                                let current_resolver = resolver.load_full();
                                match current_resolver
                                    .resolve_target(&cfg.target, default_port, false, &empty_blocked)
                                    .await
                                {
                                    Ok(addrs) => {
                                        let connect_timeout = Duration::from_secs(cfg.connect_timeout_secs.max(1));
                                        let idle_timeout = Duration::from_secs(cfg.idle_timeout_secs.max(10));
                                        let mut connected_any = false;
                                        for addr in addrs {
                                            match connect_tcp_with_options(
                                                addr,
                                                cfg.outbound_bind.as_deref(),
                                                connect_timeout,
                                                cfg.tcp_nodelay,
                                                cfg.tcp_keepalive,
                                            ).await {
                                                Ok(mut upstream) => {
                                                    connected_any = true;
                                                    let pp = encode_proxy_protocol_header(cfg.proxy_protocol, peer_addr, local_addr);
                                                    if !pp.is_empty() && upstream.write_all(&pp).await.is_err() {
                                                        break;
                                                    }
                                                    if let Err(err) = pump_streams(&mut client, &mut upstream, idle_timeout, &telemetry, &conn_cancel).await {
                                                        warn!(tunnel = %cfg.name, %peer_addr, %addr, error = %err, "TCP tunnel stream ended with error");
                                                    }
                                                    break;
                                                }
                                                Err(err) => {
                                                    warn!(tunnel = %cfg.name, %peer_addr, %addr, error = %err, "TCP tunnel upstream connect failed");
                                                }
                                            }
                                        }
                                        if !connected_any {
                                            warn!(tunnel = %cfg.name, %peer_addr, target = %cfg.target, "TCP tunnel failed connecting to all resolved upstream addresses");
                                        }
                                    }
                                    Err(err) => {
                                        warn!(tunnel = %cfg.name, %peer_addr, target = %cfg.target, error = %err, "TCP tunnel upstream DNS resolve failed");
                                    }
                                }

                                telemetry.counters.active_tcp_conns.fetch_sub(1, Ordering::Relaxed);
                            });
                        }
                        Err(err) => {
                            warn!(tunnel = %cfg.name, error = %err, "TCP tunnel accept failed");
                            tokio::time::sleep(Duration::from_millis(50)).await;
                        }
                    }
                }
            }
        }
    });

    Ok(())
}

struct TunnelUdpNat {
    upstream: Arc<UdpSocket>,
    last_active_ms: AtomicU64,
}

struct PendingTunnelState {
    upstream: Option<Arc<UdpSocket>>,
    queue: Vec<Vec<u8>>,
}

struct PendingTunnelSlot {
    state: Mutex<PendingTunnelState>,
}

fn spawn_udp_tunnel(
    cfg: RawTunnelConfig,
    limits: LimitsConfig,
    resolver: Arc<ArcSwap<EdgeResolver>>,
    telemetry: TelemetryHub,
    tracker: TaskTracker,
    cancel: CancellationToken,
) -> io::Result<()> {
    let std_sock = bind_udp_socket(&cfg.listen)?;
    enable_udp_pktinfo(&std_sock);
    let listener = Arc::new(UdpSocket::from_std(std_sock)?);
    let fallback_local = listener
        .local_addr()
        .unwrap_or_else(|_| std::str::FromStr::from_str(&cfg.listen).unwrap_or_else(|_| SocketAddr::from(([0, 0, 0, 0], 0))));
    let sessions: Arc<DashMap<SocketAddr, Arc<TunnelUdpNat>>> = Arc::new(DashMap::new());
    let in_flight: Arc<DashMap<SocketAddr, Arc<PendingTunnelSlot>>> = Arc::new(DashMap::new());
    let origin = Instant::now();
    let idle_secs = cfg.idle_timeout_secs.max(30);

    tracker.clone().spawn(async move {
        let mut buf = vec![0u8; 65535];
        let default_port = split_host_port(&cfg.listen, 0).map(|(_, p)| p).unwrap_or(0);

        loop {
            tokio::select! {
                _ = cancel.cancelled() => break,
                recv = recv_udp_with_dst(&listener, &mut buf, fallback_local) => {
                    match recv {
                        Ok((len, client_addr, local_dst_ip)) => {
                            let now_ms = origin.elapsed().as_millis() as u64;
                            let existing_upstream = sessions.get(&client_addr).map(|existing| {
                                existing.last_active_ms.store(now_ms, Ordering::Relaxed);
                                Arc::clone(&existing.upstream)
                            });
                            if let Some(upstream) = existing_upstream {
                                if let Ok(sent) = upstream.send(&buf[..len]).await {
                                    telemetry.counters.bytes_tx.fetch_add(sent as u64, Ordering::Relaxed);
                                }
                                continue;
                            }

                            if let Some(slot_ref) = in_flight.get(&client_addr) {
                                let slot = Arc::clone(slot_ref.value());
                                drop(slot_ref);
                                let forward_sock = {
                                    let mut guard = slot.state.lock().unwrap_or_else(|p| p.into_inner());
                                    if let Some(ref sock) = guard.upstream {
                                        Some(Arc::clone(sock))
                                    } else {
                                        if guard.queue.len() < 64 {
                                            guard.queue.push(buf[..len].to_vec());
                                        }
                                        None
                                    }
                                };
                                if let Some(sock) = forward_sock
                                    && let Ok(sent) = sock.send(&buf[..len]).await
                                {
                                    telemetry.counters.bytes_tx.fetch_add(sent as u64, Ordering::Relaxed);
                                }
                                continue;
                            }

                            if limits.max_udp_sessions > 0 && sessions.len() >= limits.max_udp_sessions {
                                telemetry.counters.route_drops.fetch_add(1, Ordering::Relaxed);
                                continue;
                            }

                            let slot = Arc::new(PendingTunnelSlot {
                                state: Mutex::new(PendingTunnelState {
                                    upstream: None,
                                    queue: vec![buf[..len].to_vec()],
                                }),
                            });
                            in_flight.insert(client_addr, Arc::clone(&slot));

                            let cfg = cfg.clone();
                            let resolver = Arc::clone(&resolver);
                            let telemetry = telemetry.clone();
                            let sessions = Arc::clone(&sessions);
                            let in_flight = Arc::clone(&in_flight);
                            let listener = Arc::clone(&listener);
                            let tracker_inner = tracker.clone();
                            let sess_cancel = cancel.clone();

                            tracker.spawn(async move {
                                struct PendingCleanup<'a> {
                                    map: &'a DashMap<SocketAddr, Arc<PendingTunnelSlot>>,
                                    addr: SocketAddr,
                                }
                                impl Drop for PendingCleanup<'_> {
                                    fn drop(&mut self) {
                                        self.map.remove(&self.addr);
                                    }
                                }
                                let _cleanup = PendingCleanup {
                                    map: &in_flight,
                                    addr: client_addr,
                                };

                                let empty_blocked: HashSet<IpAddr> = HashSet::new();
                                let current_resolver = resolver.load_full();
                                let addrs = match current_resolver
                                    .resolve_target(&cfg.target, default_port, false, &empty_blocked)
                                    .await
                                {
                                    Ok(addrs) => addrs,
                                    Err(err) => {
                                        warn!(tunnel = %cfg.name, %client_addr, target = %cfg.target, error = %err, "UDP tunnel upstream DNS resolve failed");
                                        return;
                                    }
                                };

                                let mut upstream_opt = None;
                                let mut last_err = None;
                                for candidate in addrs {
                                    match bind_ephemeral_udp_for_target(candidate, cfg.outbound_bind.as_deref()).await {
                                        Ok(sock) => {
                                            upstream_opt = Some(sock);
                                            break;
                                        }
                                        Err(err) => {
                                            last_err = Some(err);
                                        }
                                    }
                                }
                                let Some(sock) = upstream_opt else {
                                    if let Some(err) = last_err {
                                        warn!(tunnel = %cfg.name, %client_addr, target = %cfg.target, error = %err, "Failed binding outbound UDP tunnel socket");
                                    } else {
                                        warn!(tunnel = %cfg.name, %client_addr, target = %cfg.target, "UDP tunnel upstream DNS returned no addresses");
                                    }
                                    return;
                                };

                                let upstream = Arc::new(sock);
                                let queued = {
                                    let mut guard = slot.state.lock().unwrap_or_else(|p| p.into_inner());
                                    let drained = std::mem::take(&mut guard.queue);
                                    guard.upstream = Some(Arc::clone(&upstream));
                                    drained
                                };

                                for pkt in &queued {
                                    if let Ok(sent) = upstream.send(pkt).await {
                                        telemetry.counters.bytes_tx.fetch_add(sent as u64, Ordering::Relaxed);
                                    }
                                }

                                let nat = Arc::new(TunnelUdpNat {
                                    upstream: Arc::clone(&upstream),
                                    last_active_ms: AtomicU64::new(now_ms),
                                });

                                if sessions.insert(client_addr, Arc::clone(&nat)).is_none() {
                                    telemetry.counters.active_udp_sessions.fetch_add(1, Ordering::Relaxed);
                                }
                                telemetry.counters.total_udp_sessions.fetch_add(1, Ordering::Relaxed);

                                tracker_inner.spawn(async move {
                                    let mut rbuf = vec![0u8; 8192];
                                    let idle_ms = idle_secs * 1000;
                                    let mut idle_tick = tokio::time::interval(Duration::from_secs(15));
                                    idle_tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
                                    idle_tick.tick().await;

                                    loop {
                                        tokio::select! {
                                            _ = sess_cancel.cancelled() => break,
                                            _ = idle_tick.tick() => {
                                                let now = origin.elapsed().as_millis() as u64;
                                                let last = nat.last_active_ms.load(Ordering::Relaxed);
                                                if now.saturating_sub(last) >= idle_ms {
                                                    break;
                                                }
                                            }
                                            r = upstream.recv(&mut rbuf) => {
                                                match r {
                                                    Ok(n) => {
                                                        let ts = origin.elapsed().as_millis() as u64;
                                                        nat.last_active_ms.store(ts, Ordering::Relaxed);
                                                        if let Ok(sent) = send_udp_with_src(&listener, &rbuf[..n], client_addr, local_dst_ip).await {
                                                            telemetry.counters.bytes_rx.fetch_add(sent as u64, Ordering::Relaxed);
                                                        }
                                                    }
                                                    Err(_) => break,
                                                }
                                            }
                                        }
                                    }

                                    if sessions.remove_if(&client_addr, |_, cur| Arc::ptr_eq(cur, &nat)).is_some() {
                                        telemetry.counters.active_udp_sessions.fetch_sub(1, Ordering::Relaxed);
                                    }
                                });
                            });
                        }
                        Err(err) => {
                            warn!(tunnel = %cfg.name, error = %err, "UDP tunnel recv failed");
                            tokio::time::sleep(Duration::from_millis(20)).await;
                        }
                    }
                }
            }
        }
    });

    Ok(())
}
