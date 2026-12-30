use std::sync::Arc;
use std::time::Duration;

use arc_swap::ArcSwap;
use tokio::sync::Mutex;
use tokio_util::sync::CancellationToken;
use tokio_util::task::TaskTracker;
use tracing::{error, info, warn};

use crate::auth::ClientAuthStore;
use crate::certs::LeafCertStore;
use crate::config::{DnsResolverConfig, EdgeConfig, EdgeProtocol, ListenersConfig, RouterTable};
use crate::connections::ConnectionRegistry;
use crate::handlers::raw_tunnel::TunnelManager;
use crate::handlers::tcp_proxy::spawn_tcp_listener;
use crate::handlers::udp_proxy::spawn_quic_listener;
use crate::mitm::MitmRuntime;
use crate::resolver::EdgeResolver;
use crate::rules::CompiledRulesEngine;
use crate::telemetry::{CallbackSink, EdgeStatsSnapshot, TelemetryHub, TrafficEvent};
use crate::update_log_level;

struct PrimaryListenersGuard {
    accept_cancel: CancellationToken,
    accept_tracker: TaskTracker,
    listeners_cfg: ListenersConfig,
}

pub struct EdgeEngine {
    runtime: tokio::runtime::Runtime,
    root_cancel: CancellationToken,
    tracker: TaskTracker,
    router: Arc<ArcSwap<RouterTable>>,
    resolver: Arc<ArcSwap<EdgeResolver>>,
    auth: Arc<ClientAuthStore>,
    certs: LeafCertStore,
    mitm: Arc<MitmRuntime>,
    connections: Arc<ConnectionRegistry>,
    reload_lock: std::sync::Mutex<()>,
    last_dns_cfg: Mutex<DnsResolverConfig>,
    primary_guard: Mutex<Option<PrimaryListenersGuard>>,
    tunnels: Mutex<TunnelManager>,
    telemetry: TelemetryHub,
}

// Distinguish TCP and UDP so TLS and QUIC may legitimately share a port.
fn listener_endpoints(config: &EdgeConfig) -> Result<Vec<(bool, std::net::SocketAddr)>, String> {
    use crate::config::TunnelProtocol;
    let mut endpoints = Vec::new();
    let mut add = |udp: bool, value: &str| -> Result<(), String> {
        let addr: std::net::SocketAddr = value.trim().parse()
            .map_err(|_| format!("Invalid listener address: {value}"))?;
        if addr.port() != 0 && endpoints.contains(&(udp, addr)) {
            return Err(format!("Duplicate {} listener on {addr}", if udp { "UDP" } else { "TCP" }));
        }
        endpoints.push((udp, addr));
        Ok(())
    };
    let l = &config.listeners;
    for (udp, addr) in [
        (false, &l.http_listen), (false, &l.tls_listen), (false, &l.alt_tls_listen),
        (true, &l.quic_listen), (true, &l.alt_quic_listen),
    ] {
        if let Some(value) = addr.as_deref().filter(|s| !s.trim().is_empty()) {
            add(udp, value)?;
        }
    }
    let mut ids = std::collections::HashSet::new();
    for t in config.raw_forwards.iter().filter(|t| t.enabled) {
        if t.target.trim().is_empty() || t.listen.trim().is_empty() {
            return Err(format!("Tunnel '{}' requires both listener and target", t.name));
        }
        if !t.id.is_empty() && !ids.insert(&t.id) {
            return Err(format!("Duplicate tunnel id: {}", t.id));
        }
        if t.protocol != TunnelProtocol::Udp {
            add(false, &t.listen)?;
        }
        if t.protocol != TunnelProtocol::Tcp {
            add(true, &t.listen)?;
        }
    }
    Ok(endpoints)
}

impl EdgeEngine {
    pub fn start(config_json: &str, sink: CallbackSink) -> Result<Self, String> {
        let config: EdgeConfig =
            serde_json::from_str(config_json).map_err(|e| format!("Invalid EdgeConfig JSON: {e}"))?;
        listener_endpoints(&config)?;
        update_log_level(&config.log_level);
        let table = RouterTable::compile(config.clone()).map_err(|e| e.to_string())?;

        let runtime = tokio::runtime::Builder::new_multi_thread()
            .enable_all()
            .thread_name("proxy-edge-worker")
            .build()
            .map_err(|e| format!("Failed creating Tokio runtime: {e}"))?;

        let root_cancel = CancellationToken::new();
        let tracker = TaskTracker::new();
        let (telemetry, mut event_rx) = TelemetryHub::new(sink);

        // Background batching task for TrafficEvent callback
        {
            let sink_copy = sink;
            let cancel = root_cancel.clone();
            tracker.spawn_on(
                async move {
                    let mut batch: Vec<TrafficEvent> = Vec::with_capacity(64);
                    let mut ticker = tokio::time::interval(Duration::from_millis(200));
                    loop {
                        tokio::select! {
                            _ = cancel.cancelled() => break,
                            maybe = event_rx.recv() => {
                                match maybe {
                                    Some(ev) => {
                                        batch.push(ev);
                                        if batch.len() >= 64
                                            && let Ok(json) = serde_json::to_string(&batch)
                                        {
                                            sink_copy.emit_event_json(&json);
                                            batch.clear();
                                        }
                                    }
                                    None => break,
                                }
                            }
                            _ = ticker.tick() => {
                                if !batch.is_empty()
                                    && let Ok(json) = serde_json::to_string(&batch)
                                {
                                    sink_copy.emit_event_json(&json);
                                    batch.clear();
                                }
                            }
                        }
                    }

                    // Drain and flush any remaining queued events before shutdown
                    while let Ok(ev) = event_rx.try_recv() {
                        batch.push(ev);
                    }
                    if !batch.is_empty()
                        && let Ok(json) = serde_json::to_string(&batch)
                    {
                        sink_copy.emit_event_json(&json);
                    }
                },
                runtime.handle(),
            );
        }

        let dns_cfg = config.dns_resolver.clone();
        let initial_resolver = runtime
            .block_on(async { EdgeResolver::new(&dns_cfg) })
            .map_err(|e| e.to_string())?;
        let resolver = Arc::new(ArcSwap::from_pointee(initial_resolver));
        let router = Arc::new(ArcSwap::from_pointee(table));
        let auth = Arc::new(ClientAuthStore::new(&config.auth, &config.listeners));
        let certs = LeafCertStore::new();
        let mitm = Arc::new(MitmRuntime::new_with_certs(certs.clone()));
        mitm.update_rules(CompiledRulesEngine::compile(&config.proxy_rules, &config.js_assets));
        mitm.roto_engine().reload(&config.roto_scripts);
        mitm.configure(&config.mitm)?;
        runtime.block_on(mitm.configure_quic(&config.mitm, &router, &resolver))?;
        let connections = Arc::new(ConnectionRegistry::new());

        // Background auth whitelist expiration sweeper (30s)
        {
            let auth_sweep = Arc::clone(&auth);
            let cancel = root_cancel.clone();
            tracker.spawn_on(
                async move {
                    let mut interval = tokio::time::interval(Duration::from_secs(30));
                    interval.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
                    interval.tick().await;
                    loop {
                        tokio::select! {
                            _ = cancel.cancelled() => break,
                            _ = interval.tick() => {
                                auth_sweep.prune_expired();
                            }
                        }
                    }
                },
                runtime.handle(),
            );
        }

        let engine = Self {
            runtime,
            root_cancel,
            tracker,
            router,
            resolver,
            auth,
            certs,
            mitm,
            connections,
            reload_lock: std::sync::Mutex::new(()),
            last_dns_cfg: Mutex::new(dns_cfg),
            primary_guard: Mutex::new(None),
            tunnels: Mutex::new(TunnelManager::default()),
            telemetry,
        };

        engine.apply_listeners_and_tunnels(&config)?;
        info!(
            sni_rules = config.sni_routes.len(),
            tunnels = config.raw_forwards.len(),
            "proxy_edge engine started"
        );
        Ok(engine)
    }

    pub fn reload(&self, config_json: &str) -> Result<(), String> {
        let config: EdgeConfig =
            serde_json::from_str(config_json).map_err(|e| format!("Invalid EdgeConfig JSON: {e}"))?;
        let _lock = self.reload_lock.lock().map_err(|_| "reload lock poisoned".to_string())?;
        let table = RouterTable::compile(config.clone()).map_err(|e| e.to_string())?;
        let previous = self.router.load_full();
        let current = listener_endpoints(&previous.config)?;
        // Probe new ports before cancelling any accept loops. The real bind can
        // still fail, so keep rollback for races and same-port address changes.
        for (udp, addr) in listener_endpoints(&config)? {
            if current.iter().any(|(u, a)| *u == udp && a.port() == addr.port()) {
                continue;
            }
            let probe = if udp {
                std::net::UdpSocket::bind(addr).map(drop)
            } else {
                std::net::TcpListener::bind(addr).map(drop)
            };
            probe.map_err(|e| format!("Listener {addr} unavailable: {e}"))?;
        }
        let apply = |cfg: &EdgeConfig| -> Result<(), String> {
            self.mitm.configure(&cfg.mitm)?;
            self.runtime.block_on(self.mitm.configure_quic(&cfg.mitm, &self.router, &self.resolver))?;
            self.apply_listeners_and_tunnels(cfg)
        };
        if let Err(err) = apply(&config) {
            if let Err(rollback) = apply(&previous.config) {
                return Err(format!("Reload failed: {err}. Rollback failed: {rollback}"));
            }
            return Err(err);
        }
        update_log_level(&config.log_level);
        self.auth.update(&config.auth, &config.listeners);
        self.mitm.update_rules(CompiledRulesEngine::compile(&config.proxy_rules, &config.js_assets));
        self.mitm.roto_engine().reload(&config.roto_scripts);
        self.router.store(Arc::new(table));

        info!(
            sni_rules = config.sni_routes.len(),
            tunnels = config.raw_forwards.len(),
            "proxy_edge configuration reloaded"
        );
        Ok(())
    }

    pub fn auth_store(&self) -> &Arc<ClientAuthStore> {
        &self.auth
    }

    pub fn cert_store(&self) -> &LeafCertStore {
        &self.certs
    }

    pub fn stats_snapshot(&self) -> EdgeStatsSnapshot {
        let mut snap = self.telemetry.counters.snapshot();
        snap.mitm_ready = self.mitm.is_ready();
        snap.ca_loaded = self.certs.has_ca();
        snap.ech_keys_loaded = self.mitm.has_ech_keys();
        let quic_addr = self.mitm.quic_mitm_addr();
        snap.quic_mitm_ready = quic_addr.is_some();
        snap.quic_mitm_port = quic_addr.map(|a| a.port()).unwrap_or(0);
        snap.leaf_cert_cache_len = self.certs.len();
        snap.roto_error_count = self.mitm.roto_engine().errors_snapshot().len();
        snap
    }

    pub fn clear_cert_cache(&self) -> i32 {
        let Ok(_lock) = self.reload_lock.lock() else { return -1 };
        let config = self.router.load_full();
        if let Err(err) = self.runtime.block_on(self.mitm.rebuild_quic(&config.config.mitm, &self.router, &self.resolver)) {
            error!(error = %err, "Failed rebuilding QUIC certificate cache");
            return -1;
        }
        let cleared = self.certs.clear();
        if let Err(err) = self.mitm.clear_cache() {
            error!(error = %err, "Failed clearing rama MITM relay cache");
            return -1;
        }
        info!(cleared, "Leaf certificate cache & rama MITM caches cleared via FFI");
        0
    }

    pub fn list_connections_json(&self) -> String {
        let items = self.connections.snapshot();
        serde_json::to_string(&items).unwrap_or_else(|_| "[]".to_string())
    }

    pub fn kill_connection(&self, conn_id: u64) -> i32 {
        if self.connections.kill(conn_id) {
            info!(conn_id, "Killed active connection via FFI");
            0
        } else {
            1
        }
    }

    pub fn set_connection_degradation(&self, conn_id: u64, profile_json: &str) -> i32 {
        let profile: crate::connections::DegradationProfile =
            match serde_json::from_str(profile_json) {
                Ok(p) => p,
                Err(err) => {
                    warn!(conn_id, error = %err, "Invalid degradation profile JSON");
                    return -3;
                }
            };
        if self.connections.set_degradation(conn_id, profile) {
            info!(conn_id, "Updated connection degradation profile via FFI");
            0
        } else {
            1
        }
    }

    pub fn connection_registry(&self) -> &Arc<ConnectionRegistry> {
        &self.connections
    }

    pub fn roto_errors_json(&self) -> String {
        let errs = self.mitm.roto_engine().errors_snapshot();
        serde_json::to_string(&errs).unwrap_or_else(|_| "{}".to_string())
    }

    pub fn stop(self) {
        info!("Stopping proxy_edge engine...");
        self.runtime.block_on(async {
            {
                let mut guard = self.primary_guard.lock().await;
                if let Some(prev) = guard.take() {
                    prev.accept_cancel.cancel();
                    prev.accept_tracker.close();
                    let _ = tokio::time::timeout(Duration::from_secs(2), prev.accept_tracker.wait()).await;
                }
            }
            {
                let mut tunnels = self.tunnels.lock().await;
                tunnels.stop_all(&self.telemetry).await;
            }
            self.root_cancel.cancel();
            self.tracker.close();
            let _ = tokio::time::timeout(Duration::from_secs(3), self.tracker.wait()).await;
        });
        self.runtime.shutdown_timeout(Duration::from_secs(2));
    }

    fn apply_listeners_and_tunnels(&self, config: &EdgeConfig) -> Result<(), String> {
        let _guard = self.runtime.enter();
        self.runtime.block_on(async {
            // 1. Rebuild resolver only if DNS config changed
            {
                let mut dns_lock = self.last_dns_cfg.lock().await;
                if *dns_lock != config.dns_resolver {
                    let next_resolver = EdgeResolver::new(&config.dns_resolver).map_err(|e| e.to_string())?;
                    self.resolver.store(Arc::new(next_resolver));
                    *dns_lock = config.dns_resolver.clone();
                }
            }

            // 2. Restart primary listeners (80/443 & alt-ports) only if listener addresses changed
            {
                let mut primary = self.primary_guard.lock().await;
                let changed = match primary.as_ref() {
                    Some(cur) => {
                        cur.listeners_cfg.http_listen != config.listeners.http_listen
                            || cur.listeners_cfg.tls_listen != config.listeners.tls_listen
                            || cur.listeners_cfg.quic_listen != config.listeners.quic_listen
                            || cur.listeners_cfg.alt_tls_listen != config.listeners.alt_tls_listen
                            || cur.listeners_cfg.alt_quic_listen != config.listeners.alt_quic_listen
                    }
                    None => true,
                };

                if changed {
                    if let Some(prev) = primary.take() {
                        prev.accept_cancel.cancel();
                        prev.accept_tracker.close();
                        let _ = tokio::time::timeout(Duration::from_secs(2), prev.accept_tracker.wait()).await;
                    }

                    let accept_cancel = self.root_cancel.child_token();
                    let accept_tracker = TaskTracker::new();
                    if let Some(http_addr) = config
                        .listeners
                        .http_listen
                        .as_deref()
                        .map(str::trim)
                        .filter(|s| !s.is_empty())
                        && let Err(err) = spawn_tcp_listener(
                            http_addr.to_string(),
                            EdgeProtocol::Http,
                            Arc::clone(&self.router),
                            Arc::clone(&self.resolver),
                            Arc::clone(&self.auth),
                            Arc::clone(&self.mitm),
                            Arc::clone(&self.connections),
                            self.telemetry.clone(),
                            accept_tracker.clone(),
                            accept_cancel.clone(),
                            self.tracker.clone(),
                            self.root_cancel.clone(),
                        )
                    {
                        accept_cancel.cancel();
                        accept_tracker.close();
                        let _ = tokio::time::timeout(Duration::from_secs(1), accept_tracker.wait()).await;
                        error!(listen = %http_addr, error = %err, "Failed to bind HTTP ingress");
                        return Err(format!("Failed binding HTTP listener on {http_addr}: {err}"));
                    }

                    if let Some(tls_addr) = config
                        .listeners
                        .tls_listen
                        .as_deref()
                        .map(str::trim)
                        .filter(|s| !s.is_empty())
                        && let Err(err) = spawn_tcp_listener(
                            tls_addr.to_string(),
                            EdgeProtocol::Tls,
                            Arc::clone(&self.router),
                            Arc::clone(&self.resolver),
                            Arc::clone(&self.auth),
                            Arc::clone(&self.mitm),
                            Arc::clone(&self.connections),
                            self.telemetry.clone(),
                            accept_tracker.clone(),
                            accept_cancel.clone(),
                            self.tracker.clone(),
                            self.root_cancel.clone(),
                        )
                    {
                        accept_cancel.cancel();
                        accept_tracker.close();
                        let _ = tokio::time::timeout(Duration::from_secs(1), accept_tracker.wait()).await;
                        error!(listen = %tls_addr, error = %err, "Failed to bind TLS ingress");
                        return Err(format!("Failed binding TLS listener on {tls_addr}: {err}"));
                    }

                    if let Some(alt_tls_addr) = config
                        .listeners
                        .alt_tls_listen
                        .as_deref()
                        .map(str::trim)
                        .filter(|s| !s.is_empty())
                        && let Err(err) = spawn_tcp_listener(
                            alt_tls_addr.to_string(),
                            EdgeProtocol::Tls,
                            Arc::clone(&self.router),
                            Arc::clone(&self.resolver),
                            Arc::clone(&self.auth),
                            Arc::clone(&self.mitm),
                            Arc::clone(&self.connections),
                            self.telemetry.clone(),
                            accept_tracker.clone(),
                            accept_cancel.clone(),
                            self.tracker.clone(),
                            self.root_cancel.clone(),
                        )
                    {
                        accept_cancel.cancel();
                        accept_tracker.close();
                        let _ = tokio::time::timeout(Duration::from_secs(1), accept_tracker.wait()).await;
                        error!(listen = %alt_tls_addr, error = %err, "Failed to bind Alt-TLS ingress");
                        return Err(format!("Failed binding Alt-TLS listener on {alt_tls_addr}: {err}"));
                    }

                    if let Some(quic_addr) = config
                        .listeners
                        .quic_listen
                        .as_deref()
                        .map(str::trim)
                        .filter(|s| !s.is_empty())
                        && let Err(err) = spawn_quic_listener(
                            quic_addr.to_string(),
                            Arc::clone(&self.router),
                            Arc::clone(&self.resolver),
                            Arc::clone(&self.auth),
                            Arc::clone(&self.mitm),
                            self.telemetry.clone(),
                            accept_tracker.clone(),
                            accept_cancel.clone(),
                            self.tracker.clone(),
                            self.root_cancel.clone(),
                        )
                    {
                        accept_cancel.cancel();
                        accept_tracker.close();
                        let _ = tokio::time::timeout(Duration::from_secs(1), accept_tracker.wait()).await;
                        error!(listen = %quic_addr, error = %err, "Failed to bind QUIC ingress");
                        return Err(format!("Failed binding QUIC listener on {quic_addr}: {err}"));
                    }

                    if let Some(alt_quic_addr) = config
                        .listeners
                        .alt_quic_listen
                        .as_deref()
                        .map(str::trim)
                        .filter(|s| !s.is_empty())
                        && let Err(err) = spawn_quic_listener(
                            alt_quic_addr.to_string(),
                            Arc::clone(&self.router),
                            Arc::clone(&self.resolver),
                            Arc::clone(&self.auth),
                            Arc::clone(&self.mitm),
                            self.telemetry.clone(),
                            accept_tracker.clone(),
                            accept_cancel.clone(),
                            self.tracker.clone(),
                            self.root_cancel.clone(),
                        )
                    {
                        accept_cancel.cancel();
                        accept_tracker.close();
                        let _ = tokio::time::timeout(Duration::from_secs(1), accept_tracker.wait()).await;
                        error!(listen = %alt_quic_addr, error = %err, "Failed to bind Alt-QUIC ingress");
                        return Err(format!("Failed binding Alt-QUIC listener on {alt_quic_addr}: {err}"));
                    }

                    *primary = Some(PrimaryListenersGuard {
                        accept_cancel,
                        accept_tracker,
                        listeners_cfg: config.listeners.clone(),
                    });
                }
            }

            // 3. Reconcile raw TCP/UDP tunnels (only starts/stops changed ones)
            {
                let mut tunnels = self.tunnels.lock().await;
                tunnels
                    .reconcile(
                        &config.raw_forwards,
                        &config.limits,
                        &self.resolver,
                        &self.telemetry,
                        &self.root_cancel,
                    )
                    .await?;
            }

            Ok(())
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::protocol::quic::{test_helpers::build_synthetic_initial, QUIC_V1};
    use crate::protocol::tls::{
        parse_tls_record_client_hello, test_helpers::*, ClientHelloParseResult,
    };
    use std::net::TcpListener as StdTcpListener;
    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    use tokio::net::{TcpStream, UdpSocket};

    fn free_tcp_port() -> u16 {
        let l = StdTcpListener::bind("127.0.0.1:0").unwrap();
        l.local_addr().unwrap().port()
    }

    fn free_udp_port() -> u16 {
        let s = std::net::UdpSocket::bind("127.0.0.1:0").unwrap();
        s.local_addr().unwrap().port()
    }

    #[test]
    fn engine_forwards_sni_tls_quic_and_raw_udp_tunnel_end_to_end() {
        let rt = tokio::runtime::Runtime::new().unwrap();

        let (tls_echo_port, quic_echo_port, udp_echo_port) = rt.block_on(async {
            let tls_listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let tls_port = tls_listener.local_addr().unwrap().port();
            tokio::spawn(async move {
                if let Ok((mut s, _)) = tls_listener.accept().await {
                    let mut buf = [0u8; 512];
                    if let Ok(n) = s.read(&mut buf).await {
                        if let ClientHelloParseResult::Parsed(info) = parse_tls_record_client_hello(&buf[..n]) {
                            assert_eq!(info.sni.as_deref(), Some("app.example.test"));
                        }
                        let _ = s.write_all(b"OK_SNI").await;
                    }
                }
            });

            let quic_echo = UdpSocket::bind("127.0.0.1:0").await.unwrap();
            let quic_port = quic_echo.local_addr().unwrap().port();
            tokio::spawn(async move {
                let mut buf = [0u8; 2048];
                if let Ok((n, peer)) = quic_echo.recv_from(&mut buf).await {
                    let mut reply = b"QUIC_OK:".to_vec();
                    reply.extend_from_slice(&buf[..n.min(16)]);
                    let _ = quic_echo.send_to(&reply, peer).await;
                }
            });

            let udp_echo = UdpSocket::bind("127.0.0.1:0").await.unwrap();
            let udp_port = udp_echo.local_addr().unwrap().port();
            tokio::spawn(async move {
                let mut buf = [0u8; 512];
                if let Ok((n, peer)) = udp_echo.recv_from(&mut buf).await {
                    let _ = udp_echo.send_to(&buf[..n], peer).await;
                }
            });

            (tls_port, quic_port, udp_port)
        });

        let ingress_tls_port = free_tcp_port();
        let ingress_quic_port = free_udp_port();
        let tunnel_udp_port = free_udp_port();

        let cfg = serde_json::json!({
            "log_level": "debug",
            "listeners": {
                "http_listen": null,
                "tls_listen": format!("127.0.0.1:{ingress_tls_port}"),
                "quic_listen": format!("127.0.0.1:{ingress_quic_port}"),
                "kestrel_http": "127.0.0.1:5080",
                "kestrel_https": "127.0.0.1:5443"
            },
            "sni_routes": [
                {
                    "id": "r1",
                    "name": "Example TLS",
                    "enabled": true,
                    "pattern": ".example.test",
                    "protocols": ["tls"],
                    "target": format!("127.0.0.1:{tls_echo_port}"),
                    "mode": "direct"
                },
                {
                    "id": "r2",
                    "name": "Example QUIC",
                    "enabled": true,
                    "pattern": ".quic.test",
                    "protocols": ["quic"],
                    "target": format!("127.0.0.1:{quic_echo_port}"),
                    "mode": "direct"
                }
            ],
            "raw_forwards": [{
                "id": "t1",
                "name": "Brawl UDP",
                "enabled": true,
                "protocol": "udp",
                "listen": format!("127.0.0.1:{tunnel_udp_port}"),
                "target": format!("127.0.0.1:{udp_echo_port}")
            }]
        });

        let sink = CallbackSink {
            log_cb: None,
            event_cb: None,
            user_data: 0,
        };
        let engine = EdgeEngine::start(&cfg.to_string(), sink).expect("engine should start");

        rt.block_on(async {
            // 1. Test TLS SNI forwarding
            let hs = build_client_hello_handshake(Some("app.example.test"), &["http/1.1"]);
            let rec = wrap_tls_record(&hs);
            let mut client = TcpStream::connect(format!("127.0.0.1:{ingress_tls_port}")).await.unwrap();
            client.write_all(&rec).await.unwrap();
            let mut resp = [0u8; 64];
            let n = client.read(&mut resp).await.unwrap();
            assert_eq!(&resp[..n], b"OK_SNI");

            // 2. Test QUIC Initial SNI decryption + UDP NAT forwarding (verifies no DashMap deadlock!)
            let quic_hs = build_client_hello_handshake(Some("api.quic.test"), &["h3"]);
            let dcid = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
            let quic_pkt = build_synthetic_initial(QUIC_V1, &dcid, 1, 0, &quic_hs);
            let qcli = UdpSocket::bind("127.0.0.1:0").await.unwrap();
            qcli.send_to(&quic_pkt, format!("127.0.0.1:{ingress_quic_port}")).await.unwrap();
            let mut qresp = [0u8; 256];
            let (qn, _) = tokio::time::timeout(Duration::from_secs(2), qcli.recv_from(&mut qresp))
                .await
                .unwrap()
                .unwrap();
            assert!(qresp[..qn].starts_with(b"QUIC_OK:"));

            // 3. Test raw UDP tunnel forwarding
            let ucli = UdpSocket::bind("127.0.0.1:0").await.unwrap();
            ucli.send_to(b"BRAWL_PING", format!("127.0.0.1:{tunnel_udp_port}")).await.unwrap();
            let mut uresp = [0u8; 64];
            let (un, _) = tokio::time::timeout(Duration::from_secs(2), ucli.recv_from(&mut uresp))
                .await
                .unwrap()
                .unwrap();
            assert_eq!(&uresp[..un], b"BRAWL_PING");
        });

        let snap = engine.stats_snapshot();
        assert!(snap.total_tcp_conns >= 1);
        assert!(snap.total_udp_sessions >= 2);
        engine.stop();
    }

    #[test]
    fn reload_updates_tunnel_target_same_listen_port_and_dynamic_origin_blocks_localhost() {
        let rt = tokio::runtime::Runtime::new().unwrap();
        let (echo1, echo2) = rt.block_on(async {
            let s1 = UdpSocket::bind("127.0.0.1:0").await.unwrap();
            let p1 = s1.local_addr().unwrap().port();
            tokio::spawn(async move {
                let mut buf = [0u8; 64];
                while let Ok((_, peer)) = s1.recv_from(&mut buf).await {
                    let _ = s1.send_to(b"TARGET_ONE", peer).await;
                }
            });

            let s2 = UdpSocket::bind("127.0.0.1:0").await.unwrap();
            let p2 = s2.local_addr().unwrap().port();
            tokio::spawn(async move {
                let mut buf = [0u8; 64];
                while let Ok((_, peer)) = s2.recv_from(&mut buf).await {
                    let _ = s2.send_to(b"TARGET_TWO", peer).await;
                }
            });
            (p1, p2)
        });

        let tunnel_port = free_udp_port();
        let tls_port = free_tcp_port();

        let make_cfg = |target_port: u16| {
            serde_json::json!({
                "listeners": {
                    "http_listen": null,
                    "tls_listen": format!("127.0.0.1:{tls_port}"),
                    "quic_listen": null,
                    "kestrel_http": "127.0.0.1:5080",
                    "kestrel_https": "127.0.0.1:5443"
                },
                "default_policy": "dynamic_sni",
                "raw_forwards": [{
                    "id": "t-rebind",
                    "name": "Rebind Test",
                    "enabled": true,
                    "protocol": "udp",
                    "listen": format!("127.0.0.1:{tunnel_port}"),
                    "target": format!("127.0.0.1:{target_port}")
                }]
            })
            .to_string()
        };

        let sink = CallbackSink {
            log_cb: None,
            event_cb: None,
            user_data: 0,
        };
        let engine = EdgeEngine::start(&make_cfg(echo1), sink).expect("engine start");
        let busy = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let mut broken: serde_json::Value = serde_json::from_str(&make_cfg(echo2)).unwrap();
        broken["listeners"]["tls_listen"] = busy.local_addr().unwrap().to_string().into();
        assert!(engine.reload(&broken.to_string()).is_err());
        std::net::TcpStream::connect(("127.0.0.1", tls_port)).expect("previous listener retained");
        let mut duplicate: serde_json::Value = serde_json::from_str(&make_cfg(echo2)).unwrap();
        duplicate["listeners"]["quic_listen"] = format!("127.0.0.1:{tunnel_port}").into();
        assert!(engine.reload(&duplicate.to_string()).is_err());

        rt.block_on(async {
            let cli = UdpSocket::bind("127.0.0.1:0").await.unwrap();
            cli.send_to(b"1", format!("127.0.0.1:{tunnel_port}")).await.unwrap();
            let mut buf = [0u8; 64];
            let (n, _) = tokio::time::timeout(Duration::from_secs(2), cli.recv_from(&mut buf))
                .await
                .unwrap()
                .unwrap();
            assert_eq!(&buf[..n], b"TARGET_ONE");
        });

        engine.reload(&make_cfg(echo2)).expect("reload same port with updated target must not fail EADDRINUSE");

        rt.block_on(async {
            let cli = UdpSocket::bind("127.0.0.1:0").await.unwrap();
            cli.send_to(b"2", format!("127.0.0.1:{tunnel_port}")).await.unwrap();
            let mut buf = [0u8; 64];
            let (n, _) = tokio::time::timeout(Duration::from_secs(2), cli.recv_from(&mut buf))
                .await
                .unwrap()
                .unwrap();
            assert_eq!(&buf[..n], b"TARGET_TWO");

            // DynamicOrigin SSRF check: SNI resolving to localhost / literal loopback must be closed cleanly
            let hs = build_client_hello_handshake(Some("127.0.0.1"), &["http/1.1"]);
            let rec = wrap_tls_record(&hs);
            let mut tcp = TcpStream::connect(format!("127.0.0.1:{tls_port}")).await.unwrap();
            tcp.write_all(&rec).await.unwrap();
            let mut r = [0u8; 32];
            let n = tokio::time::timeout(Duration::from_secs(2), tcp.read(&mut r)).await.unwrap().unwrap();
            assert_eq!(n, 0);
        });

        engine.stop();
    }

    #[test]
    fn require_auth_blocks_unlisted_tls_then_allows_after_whitelist_and_alt_port_binds() {
        let rt = tokio::runtime::Runtime::new().unwrap();
        let echo_port = rt.block_on(async {
            let l = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let port = l.local_addr().unwrap().port();
            tokio::spawn(async move {
                while let Ok((mut s, _)) = l.accept().await {
                    let mut buf = [0u8; 256];
                    if s.read(&mut buf).await.is_ok() {
                        let _ = s.write_all(b"AUTH_OK").await;
                    }
                }
            });
            port
        });

        let main_tls_port = free_tcp_port();
        let alt_tls_port = free_tcp_port();

        let cfg = serde_json::json!({
            "listeners": {
                "http_listen": null,
                "tls_listen": format!("127.0.0.1:{main_tls_port}"),
                "quic_listen": null,
                "alt_tls_listen": format!("127.0.0.1:{alt_tls_port}"),
                "alt_quic_listen": null,
                "kestrel_http": "127.0.0.1:5080",
                "kestrel_https": "127.0.0.1:5443"
            },
            "auth": {
                "alt_port_grants_auth": false,
                "sliding_extend_secs": 300
            },
            "sni_routes": [{
                "id": "r-auth",
                "name": "Protected Route",
                "enabled": true,
                "pattern": ".secret.test",
                "protocols": ["tls"],
                "target": format!("127.0.0.1:{echo_port}"),
                "mode": "direct",
                "require_auth": true
            }]
        })
        .to_string();

        let sink = CallbackSink {
            log_cb: None,
            event_cb: None,
            user_data: 0,
        };
        let engine = EdgeEngine::start(&cfg, sink).expect("engine start");

        rt.block_on(async {
            let hs = build_client_hello_handshake(Some("api.secret.test"), &["http/1.1"]);
            let rec = wrap_tls_record(&hs);

            // 1. Before whitelist -> dropped immediately
            let mut tcp = TcpStream::connect(format!("127.0.0.1:{main_tls_port}")).await.unwrap();
            tcp.write_all(&rec).await.unwrap();
            let mut r = [0u8; 32];
            let n = tokio::time::timeout(Duration::from_secs(2), tcp.read(&mut r)).await.unwrap().unwrap();
            assert_eq!(n, 0);

            // 2. Allow client via auth store -> allowed on both main and alt port
            engine
                .auth_store()
                .allow_client("127.0.0.1", Some("api.secret.test"), 60)
                .unwrap();

            let mut tcp2 = TcpStream::connect(format!("127.0.0.1:{alt_tls_port}")).await.unwrap();
            tcp2.write_all(&rec).await.unwrap();
            let mut r2 = [0u8; 32];
            let n2 = tokio::time::timeout(Duration::from_secs(2), tcp2.read(&mut r2)).await.unwrap().unwrap();
            assert_eq!(&r2[..n2], b"AUTH_OK");
        });

        engine.stop();
    }

    #[test]
    fn ech_proxy_end_to_end_through_edge_engine() {
        use crate::ech::{base64_decode, generate_ech_key};
        use rama::tls::boring::core::{
            pkey::PKey,
            ssl::{SslAcceptor, SslConnector, SslMethod, SslVerifyMode, SslVersion},
            tokio::{accept as boring_accept, connect as boring_connect},
            x509::X509,
        };
        use rcgen::{
            BasicConstraints, CertificateParams, DistinguishedName, DnType, IsCa, KeyPair,
            KeyUsagePurpose, PKCS_ECDSA_P256_SHA256,
        };

        let make_ca = || {
            let mut params = CertificateParams::default();
            params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
            let mut dn = DistinguishedName::new();
            dn.push(DnType::CommonName, "Mendako ECH E2E CA");
            params.distinguished_name = dn;
            params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign];
            let key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
            let cert = params.self_signed(&key).unwrap();
            (cert.pem(), key.serialize_pem())
        };
        let make_origin_acceptor = |host: &str| {
            let params = CertificateParams::new(vec![host.to_string()]).unwrap();
            let key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
            let cert = params.self_signed(&key).unwrap();
            let mut builder =
                SslAcceptor::mozilla_intermediate_v5(SslMethod::tls_server()).unwrap();
            builder
                .set_min_proto_version(Some(SslVersion::TLS1_3))
                .unwrap();
            builder
                .set_max_proto_version(Some(SslVersion::TLS1_3))
                .unwrap();
            builder
                .set_certificate(&X509::from_pem(cert.pem().as_bytes()).unwrap())
                .unwrap();
            builder
                .set_private_key(
                    &PKey::private_key_from_pem(key.serialize_pem().as_bytes()).unwrap(),
                )
                .unwrap();
            builder.build()
        };

        let (ca_cert_pem, ca_key_pem) = make_ca();
        let ech_key = generate_ech_key("ech.cover.test", 0x33).expect("generate ECH key");
        let ech_config_list = base64_decode(&ech_key.ech_config_list_base64).unwrap();

        let rt = tokio::runtime::Runtime::new().unwrap();
        let (secret_port, cover_port) = rt.block_on(async {
            // 1. Secret inner upstream server (should only be reached after ECH decryption)
            let secret_listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let secret_port = secret_listener.local_addr().unwrap().port();
            let secret_acceptor = make_origin_acceptor("secret.inner.test");
            tokio::spawn(async move {
                if let Ok((tcp, _)) = secret_listener.accept().await
                    && let Ok(mut tls) = boring_accept(&secret_acceptor, tcp).await
                {
                    let mut buf = [0u8; 2048];
                    let _ = tls.read(&mut buf).await;
                    let body = "ECH_INNER_OK";
                    let resp = format!(
                        "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                        body.len(),
                        body
                    );
                    let _ = tls.write_all(resp.as_bytes()).await;
                    let _ = tls.shutdown().await;
                }
            });

            // 2. Cover fallback origin server (reached by plain probe with no ECH)
            let cover_listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let cover_port = cover_listener.local_addr().unwrap().port();
            let cover_acceptor = make_origin_acceptor("ech.cover.test");
            tokio::spawn(async move {
                if let Ok((tcp, _)) = cover_listener.accept().await
                    && let Ok(mut tls) = boring_accept(&cover_acceptor, tcp).await
                {
                    let mut buf = [0u8; 2048];
                    let _ = tls.read(&mut buf).await;
                    let body = "COVER_ORIGIN_OK";
                    let resp = format!(
                        "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                        body.len(),
                        body
                    );
                    let _ = tls.write_all(resp.as_bytes()).await;
                    let _ = tls.shutdown().await;
                }
            });

            (secret_port, cover_port)
        });

        let proxy_tls_port = free_tcp_port();
        let cfg = serde_json::json!({
            "schema_version": 2,
            "listeners": {
                "http_listen": null,
                "tls_listen": format!("127.0.0.1:{proxy_tls_port}"),
                "quic_listen": null,
                "kestrel_http": "127.0.0.1:5080",
                "kestrel_https": "127.0.0.1:5443"
            },
            "mitm": {
                "enabled": true,
                "ca_cert_pem": ca_cert_pem,
                "ca_key_pem": ca_key_pem,
                "leaf_ttl_days": 7,
                "leaf_cache_capacity": 64,
                "ech_enabled": true,
                "ech_public_name": "ech.cover.test",
                "ech_config_base64": ech_key.ech_config_base64,
                "ech_config_list_base64": ech_key.ech_config_list_base64,
                "ech_private_key_base64": ech_key.private_key_base64,
                "ech_fallback_address": format!("127.0.0.1:{cover_port}")
            },
            "sni_routes": [{
                "id": "r-ech-inner",
                "name": "ECH Inner Terminate",
                "enabled": true,
                "pattern": ".inner.test",
                "protocols": ["tls"],
                "target": format!("127.0.0.1:{secret_port}"),
                "mode": "terminate"
            }]
        })
        .to_string();

        let sink = CallbackSink {
            log_cb: None,
            event_cb: None,
            user_data: 0,
        };
        let engine = EdgeEngine::start(&cfg, sink).expect("EdgeEngine start failed");
        assert!(engine.stats_snapshot().quic_mitm_ready);
        assert_eq!(engine.clear_cert_cache(), 0);
        assert!(engine.stats_snapshot().quic_mitm_ready);

        rt.block_on(async {
            // 1. Real ECH client -> EdgeEngine decrypts inner SNI = secret.inner.test -> proxies to secret origin
            let mut conn_builder = SslConnector::builder(SslMethod::tls()).unwrap();
            conn_builder.set_verify(SslVerifyMode::NONE);
            conn_builder
                .set_min_proto_version(Some(SslVersion::TLS1_3))
                .unwrap();
            conn_builder
                .set_max_proto_version(Some(SslVersion::TLS1_3))
                .unwrap();
            let connector = conn_builder.build();
            let mut ech_client_cfg = connector.configure().unwrap().verify_hostname(false);
            ech_client_cfg
                .set_ech_config_list(&ech_config_list)
                .unwrap();

            let tcp = TcpStream::connect(format!("127.0.0.1:{proxy_tls_port}"))
                .await
                .unwrap();
            let mut tls = tokio::time::timeout(
                Duration::from_secs(10),
                boring_connect(ech_client_cfg, Some("secret.inner.test"), tcp),
            )
            .await
            .expect("ECH proxy TLS handshake timed out")
            .expect("ECH proxy TLS handshake failed");

            assert!(
                tls.ssl().ech_accepted(),
                "Expected client to observe ECH accepted by EdgeEngine"
            );
            let issuer = format!("{:?}", tls.ssl().peer_certificate().unwrap().issuer_name());
            assert!(
                issuer.contains("Mendako ECH E2E CA"),
                "Expected dynamically issued leaf cert from Mendako CA, got: {issuer}"
            );

            tls.write_all(
                b"GET / HTTP/1.1\r\nHost: secret.inner.test\r\nConnection: close\r\n\r\n",
            )
            .await
            .unwrap();
            let mut resp = String::new();
            let _ = tls.read_to_string(&mut resp).await;
            assert!(
                resp.contains("200 OK") && resp.contains("ECH_INNER_OK"),
                "Unexpected ECH proxied response: {resp}"
            );

            // 2. Plain probe WITHOUT ECH hitting ech.cover.test -> transparent L4 fallback to cover origin
            let plain_cfg = connector.configure().unwrap().verify_hostname(false);
            let tcp2 = TcpStream::connect(format!("127.0.0.1:{proxy_tls_port}"))
                .await
                .unwrap();
            let mut tls2 = tokio::time::timeout(
                Duration::from_secs(10),
                boring_connect(plain_cfg, Some("ech.cover.test"), tcp2),
            )
            .await
            .expect("Cover fallback handshake timed out")
            .expect("Cover fallback handshake failed");

            let cover_issuer =
                format!("{:?}", tls2.ssl().peer_certificate().unwrap().issuer_name());
            assert!(
                !cover_issuer.contains("Mendako ECH E2E CA"),
                "Cover probe should reach real cover origin directly, got: {cover_issuer}"
            );

            tls2.write_all(b"GET / HTTP/1.1\r\nHost: ech.cover.test\r\nConnection: close\r\n\r\n")
                .await
                .unwrap();
            let mut resp2 = String::new();
            let _ = tls2.read_to_string(&mut resp2).await;
            assert!(
                resp2.contains("200 OK") && resp2.contains("COVER_ORIGIN_OK"),
                "Unexpected cover fallback response: {resp2}"
            );
        });

        engine.stop();
    }

    #[test]
    #[ignore = "Requires CURL_ECH_BIN pointing to curl built with --ech (runs in CI rust-check)"]
    fn ech_proxy_with_real_curl_ech() {
        use crate::ech::generate_ech_key;
        use rama::tls::boring::core::{
            pkey::PKey,
            ssl::{SslAcceptor, SslMethod, SslVersion},
            tokio::accept as boring_accept,
            x509::X509,
        };
        use rcgen::{
            BasicConstraints, CertificateParams, DistinguishedName, DnType, IsCa, KeyPair,
            KeyUsagePurpose, PKCS_ECDSA_P256_SHA256,
        };
        use std::process::Command;

        let curl_bin = std::env::var("CURL_ECH_BIN")
            .unwrap_or_else(|_| "/usr/local/bin/curl-ech".to_string());
        assert!(
            std::path::Path::new(&curl_bin).exists(),
            "CURL_ECH_BIN '{curl_bin}' does not exist"
        );

        let make_ca = || {
            let mut params = CertificateParams::default();
            params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
            let mut dn = DistinguishedName::new();
            dn.push(DnType::CommonName, "Mendako Curl ECH CA");
            params.distinguished_name = dn;
            params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign];
            let key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
            let cert = params.self_signed(&key).unwrap();
            (cert.pem(), key.serialize_pem())
        };
        let make_origin_acceptor = |host: &str| {
            let params = CertificateParams::new(vec![host.to_string()]).unwrap();
            let key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
            let cert = params.self_signed(&key).unwrap();
            let mut builder =
                SslAcceptor::mozilla_intermediate_v5(SslMethod::tls_server()).unwrap();
            builder
                .set_min_proto_version(Some(SslVersion::TLS1_3))
                .unwrap();
            builder
                .set_max_proto_version(Some(SslVersion::TLS1_3))
                .unwrap();
            builder
                .set_certificate(&X509::from_pem(cert.pem().as_bytes()).unwrap())
                .unwrap();
            builder
                .set_private_key(
                    &PKey::private_key_from_pem(key.serialize_pem().as_bytes()).unwrap(),
                )
                .unwrap();
            builder.build()
        };

        let (ca_cert_pem, ca_key_pem) = make_ca();
        let ech_key = generate_ech_key("ech.cover.test", 0x42).expect("generate ECH key");

        let ca_path = std::env::temp_dir().join(format!(
            "mendako-curl-ech-ca-{}.pem",
            std::process::id()
        ));
        std::fs::write(&ca_path, &ca_cert_pem).expect("write temp CA cert");

        let rt = tokio::runtime::Runtime::new().unwrap();
        let (secret_port, cover_port) = rt.block_on(async {
            let secret_listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let secret_port = secret_listener.local_addr().unwrap().port();
            let secret_acceptor = make_origin_acceptor("secret.inner.test");
            tokio::spawn(async move {
                while let Ok((tcp, _)) = secret_listener.accept().await {
                    let acc = secret_acceptor.clone();
                    tokio::spawn(async move {
                        if let Ok(mut tls) = boring_accept(&acc, tcp).await {
                            let mut buf = [0u8; 4096];
                            let _ = tls.read(&mut buf).await;
                            let body = "CURL_ECH_INNER_OK";
                            let resp = format!(
                                "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                                body.len(),
                                body
                            );
                            let _ = tls.write_all(resp.as_bytes()).await;
                            let _ = tls.shutdown().await;
                        }
                    });
                }
            });

            let cover_listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let cover_port = cover_listener.local_addr().unwrap().port();
            let cover_acceptor = make_origin_acceptor("ech.cover.test");
            tokio::spawn(async move {
                while let Ok((tcp, _)) = cover_listener.accept().await {
                    let acc = cover_acceptor.clone();
                    tokio::spawn(async move {
                        if let Ok(mut tls) = boring_accept(&acc, tcp).await {
                            let mut buf = [0u8; 4096];
                            let _ = tls.read(&mut buf).await;
                            let body = "CURL_COVER_ORIGIN_OK";
                            let resp = format!(
                                "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                                body.len(),
                                body
                            );
                            let _ = tls.write_all(resp.as_bytes()).await;
                            let _ = tls.shutdown().await;
                        }
                    });
                }
            });

            (secret_port, cover_port)
        });

        let proxy_tls_port = free_tcp_port();
        let cfg = serde_json::json!({
            "schema_version": 2,
            "listeners": {
                "http_listen": null,
                "tls_listen": format!("127.0.0.1:{proxy_tls_port}"),
                "quic_listen": null,
                "kestrel_http": "127.0.0.1:5080",
                "kestrel_https": "127.0.0.1:5443"
            },
            "mitm": {
                "enabled": true,
                "ca_cert_pem": ca_cert_pem,
                "ca_key_pem": ca_key_pem,
                "leaf_ttl_days": 7,
                "leaf_cache_capacity": 64,
                "ech_enabled": true,
                "ech_public_name": "ech.cover.test",
                "ech_config_base64": ech_key.ech_config_base64,
                "ech_config_list_base64": ech_key.ech_config_list_base64,
                "ech_private_key_base64": ech_key.private_key_base64,
                "ech_fallback_address": format!("127.0.0.1:{cover_port}")
            },
            "sni_routes": [{
                "id": "r-curl-ech",
                "name": "Curl ECH Inner Terminate",
                "enabled": true,
                "pattern": ".inner.test",
                "protocols": ["tls"],
                "target": format!("127.0.0.1:{secret_port}"),
                "mode": "terminate"
            }],
            "proxy_rules": [{
                "id": "pr-ech-hdr",
                "name": "ECH MITM Header",
                "enabled": true,
                "priority": 1,
                "host_pattern": "secret\\.inner\\.test$",
                "action": "modify",
                "set_response_headers": {
                    "x-mendako-ech-mitm": "1"
                }
            }]
        })
        .to_string();

        let sink = CallbackSink {
            log_cb: None,
            event_cb: None,
            user_data: 0,
        };
        let engine = EdgeEngine::start(&cfg, sink).expect("EdgeEngine start failed");

        // 1. Real curl-ech with strict --ech hard + ecl:<base64> and real CA verification (--cacert)
        let ech_arg = format!("ecl:{}", ech_key.ech_config_list_base64);
        let resolve_inner = format!("secret.inner.test:{proxy_tls_port}:127.0.0.1");
        let url_inner = format!("https://secret.inner.test:{proxy_tls_port}/");

        let out_ech = Command::new(&curl_bin)
            .args([
                "-v",
                "-i",
                "-sS",
                "--noproxy",
                "*",
                "--max-time",
                "10",
                "--http1.1",
                "--cacert",
                ca_path.to_str().unwrap(),
                "--resolve",
                &resolve_inner,
                "--ech",
                &ech_arg,
                "--ech",
                "hard",
                &url_inner,
            ])
            .output()
            .expect("failed to execute curl-ech");

        let stdout_ech = String::from_utf8_lossy(&out_ech.stdout);
        let stderr_ech = String::from_utf8_lossy(&out_ech.stderr);
        println!("=== curl-ech ECH stdout ===\n{stdout_ech}");
        println!("=== curl-ech ECH stderr ===\n{stderr_ech}");

        assert!(
            out_ech.status.success(),
            "curl-ech with --ech hard failed (exit {:?}):\n{stderr_ech}",
            out_ech.status.code()
        );
        assert!(
            stdout_ech.contains("CURL_ECH_INNER_OK"),
            "Expected CURL_ECH_INNER_OK from secret upstream, got: {stdout_ech}"
        );
        assert!(
            stdout_ech.to_ascii_lowercase().contains("x-mendako-ech-mitm: 1"),
            "Expected MITM-injected header x-mendako-ech-mitm: 1 through ECH relay, got:\n{stdout_ech}"
        );
        let stderr_lower = stderr_ech.to_ascii_lowercase();
        assert!(
            stderr_lower.contains("ech:") && (stderr_lower.contains("succeeded") || stderr_lower.contains("accepted")),
            "Expected curl-ech verbose output to confirm ECH succeeded/accepted:\n{stderr_ech}"
        );

        // 2. Plain curl-ech WITHOUT ECH hitting ech.cover.test -> transparent L4 fallback to cover origin
        let resolve_cover = format!("ech.cover.test:{proxy_tls_port}:127.0.0.1");
        let url_cover = format!("https://ech.cover.test:{proxy_tls_port}/");

        let out_cover = Command::new(&curl_bin)
            .args([
                "-v",
                "-i",
                "-sS",
                "--noproxy",
                "*",
                "--max-time",
                "10",
                "--http1.1",
                "-k",
                "--resolve",
                &resolve_cover,
                &url_cover,
            ])
            .output()
            .expect("failed to execute curl-ech for cover fallback");

        let stdout_cover = String::from_utf8_lossy(&out_cover.stdout);
        let stderr_cover = String::from_utf8_lossy(&out_cover.stderr);
        println!("=== curl-ech cover fallback stdout ===\n{stdout_cover}");
        println!("=== curl-ech cover fallback stderr ===\n{stderr_cover}");

        assert!(
            out_cover.status.success(),
            "curl-ech cover fallback failed (exit {:?}):\n{stderr_cover}",
            out_cover.status.code()
        );
        assert!(
            stdout_cover.contains("CURL_COVER_ORIGIN_OK"),
            "Expected CURL_COVER_ORIGIN_OK from cover origin, got: {stdout_cover}"
        );

        let _ = std::fs::remove_file(&ca_path);
        engine.stop();
    }

    #[test]
    fn ech_grease_on_non_public_name_routes_to_kestrel_not_ech_acceptor() {
        use crate::ech::generate_ech_key;
        use rcgen::{
            BasicConstraints, CertificateParams, DistinguishedName, DnType, IsCa, KeyPair,
            KeyUsagePurpose, PKCS_ECDSA_P256_SHA256,
        };

        let mut ca_params = CertificateParams::default();
        ca_params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
        let mut dn = DistinguishedName::new();
        dn.push(DnType::CommonName, "Mendako GREASE Test CA");
        ca_params.distinguished_name = dn;
        ca_params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign];
        let ca_key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
        let ca_cert = ca_params.self_signed(&ca_key).unwrap();
        let ech_key = generate_ech_key("ya.ru", 0x61).expect("generate ECH key");

        let rt = tokio::runtime::Runtime::new().unwrap();
        let kestrel_port = rt.block_on(async {
            let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let port = listener.local_addr().unwrap().port();
            tokio::spawn(async move {
                while let Ok((mut s, _)) = listener.accept().await {
                    let mut buf = [0u8; 2048];
                    let n = s.read(&mut buf).await.unwrap_or(0);
                    if n > 0 {
                        let _ = s.write_all(b"KESTREL_OK").await;
                    }
                }
            });
            port
        });

        let proxy_tls_port = free_tcp_port();
        let cfg = serde_json::json!({
            "schema_version": 2,
            "listeners": {
                "http_listen": null,
                "tls_listen": format!("127.0.0.1:{proxy_tls_port}"),
                "quic_listen": null,
                "kestrel_http": "127.0.0.1:5080",
                "kestrel_https": format!("127.0.0.1:{kestrel_port}")
            },
            "mitm": {
                "enabled": true,
                "ca_cert_pem": ca_cert.pem(),
                "ca_key_pem": ca_key.serialize_pem(),
                "leaf_ttl_days": 7,
                "leaf_cache_capacity": 64,
                "ech_enabled": true,
                "ech_public_name": "ya.ru",
                "ech_config_base64": ech_key.ech_config_base64,
                "ech_config_list_base64": ech_key.ech_config_list_base64,
                "ech_private_key_base64": ech_key.private_key_base64
            },
            "sni_routes": []
        })
        .to_string();

        let sink = CallbackSink {
            log_cb: None,
            event_cb: None,
            user_data: 0,
        };
        let engine = EdgeEngine::start(&cfg, sink).expect("EdgeEngine start failed");

        rt.block_on(async {
            // Build a TLS ClientHello with SNI=dns.kursovaya.cv + synthetic outer ECH (0xfe0d, type=0)
            // simulating browser ECH GREASE hitting the admin panel.
            let host = b"dns.kursovaya.cv";
            let mut sni_ext = Vec::new();
            sni_ext.extend_from_slice(&0x0000u16.to_be_bytes()); // server_name
            let name_len = host.len() as u16;
            sni_ext.extend_from_slice(&(name_len + 5).to_be_bytes());
            sni_ext.extend_from_slice(&(name_len + 3).to_be_bytes());
            sni_ext.push(0x00); // host_name
            sni_ext.extend_from_slice(&name_len.to_be_bytes());
            sni_ext.extend_from_slice(host);

            let mut ech_body = vec![0x00, 0x00, 0x01, 0x00, 0x01, 0x99]; // outer, config_id=0x99 (GREASE)
            ech_body.extend_from_slice(&[0x00, 0x04, 1, 2, 3, 4]);
            ech_body.extend_from_slice(&[0x00, 0x04, 5, 6, 7, 8]);
            let mut ech_ext = Vec::new();
            ech_ext.extend_from_slice(&0xfe0du16.to_be_bytes());
            ech_ext.extend_from_slice(&(ech_body.len() as u16).to_be_bytes());
            ech_ext.extend_from_slice(&ech_body);

            let mut exts = Vec::new();
            exts.extend_from_slice(&sni_ext);
            exts.extend_from_slice(&ech_ext);

            let mut hs = Vec::new();
            hs.push(0x01); // ClientHello
            hs.extend_from_slice(&[0x00, 0x00, 0x00]); // length placeholder
            hs.extend_from_slice(&[0x03, 0x03]); // TLS 1.2 legacy
            hs.extend_from_slice(&[0xbb; 32]); // random
            hs.push(0x00); // session_id_len
            hs.extend_from_slice(&[0x00, 0x02, 0x13, 0x01]); // cipher_suites
            hs.extend_from_slice(&[0x01, 0x00]); // compression
            hs.extend_from_slice(&(exts.len() as u16).to_be_bytes());
            hs.extend_from_slice(&exts);
            let hs_len = hs.len() - 4;
            hs[1] = ((hs_len >> 16) & 0xff) as u8;
            hs[2] = ((hs_len >> 8) & 0xff) as u8;
            hs[3] = (hs_len & 0xff) as u8;
            let rec = wrap_tls_record(&hs);

            let mut tcp = TcpStream::connect(format!("127.0.0.1:{proxy_tls_port}"))
                .await
                .unwrap();
            tcp.write_all(&rec).await.unwrap();
            let mut out = [0u8; 32];
            let n = tokio::time::timeout(Duration::from_secs(3), tcp.read(&mut out))
                .await
                .expect("GREASE request timed out")
                .expect("GREASE request failed");
            assert_eq!(
                &out[..n],
                b"KESTREL_OK",
                "Expected browser ECH GREASE on dns.kursovaya.cv to reach Kestrel, not ECH acceptor"
            );
        });

        engine.stop();
    }

    #[test]
    fn engine_sets_connection_degradation_and_rejects_bad_json() {
        let cfg = serde_json::json!({
            "schema_version": 2,
            "listeners": {
                "http_listen": null,
                "tls_listen": null,
                "quic_listen": null,
                "kestrel_http": "127.0.0.1:5080",
                "kestrel_https": "127.0.0.1:5443"
            }
        })
        .to_string();
        let sink = CallbackSink {
            log_cb: None,
            event_cb: None,
            user_data: 0,
        };
        let engine = EdgeEngine::start(&cfg, sink).expect("engine start");

        let entry = engine.connections.register(
            "tls",
            "127.0.0.1:5555".into(),
            Some("example.com".into()),
            "test".into(),
            "example.com:443".into(),
            &engine.root_cancel,
        );
        assert_eq!(
            engine.set_connection_degradation(entry.id, "{not json"),
            -3
        );
        assert_eq!(
            engine.set_connection_degradation(999_999, r#"{"latency_ms":50}"#),
            1
        );
        assert_eq!(
            engine.set_connection_degradation(
                entry.id,
                r#"{"bandwidth_kbps":256,"latency_ms":120,"jitter_ms":20}"#
            ),
            0
        );
        assert!(entry.throttled.load(std::sync::atomic::Ordering::Relaxed));

        engine.stop();
    }
}
