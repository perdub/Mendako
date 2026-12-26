use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

use dashmap::DashMap;
use serde::{Deserialize, Serialize};
use tokio_util::sync::CancellationToken;

/// Optional traffic degradation profile applied to a matched rule or individual connection.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct DegradationProfile {
    /// Maximum throughput in kilobits per second (0 = unlimited).
    pub bandwidth_kbps: u64,
    /// Fixed extra latency in milliseconds before forwarding.
    pub latency_ms: u64,
    /// Random jitter (+/- ms) added on top of `latency_ms`.
    pub jitter_ms: u64,
    /// Packet drop probability (0.0..=100.0) for UDP/QUIC or stall/drop chance for TCP.
    pub loss_pct: f32,
    /// Optional maximum connection lifetime in seconds (0 = unlimited).
    pub max_duration_sec: u64,
    /// Optional byte threshold after which the connection stalls/drops (0 = unlimited).
    pub stall_after_bytes: u64,
}

#[derive(Debug, Clone, Serialize)]
pub struct ConnectionSnapshot {
    pub id: u64,
    pub protocol: String,
    pub client: String,
    pub server_name: Option<String>,
    pub rule: String,
    pub target: String,
    pub bytes_tx: u64,
    pub bytes_rx: u64,
    pub started_unix_ms: u64,
    pub duration_ms: u64,
    pub throttled: bool,
}

pub struct ActiveConnectionEntry {
    pub id: u64,
    pub protocol: &'static str,
    pub client: String,
    pub server_name: Option<String>,
    pub rule: String,
    pub target: String,
    pub bytes_tx: AtomicU64,
    pub bytes_rx: AtomicU64,
    pub started_unix_ms: u64,
    pub throttled: AtomicBool,
    pub cancel: CancellationToken,
}

#[derive(Default)]
pub struct ConnectionRegistry {
    next_id: AtomicU64,
    entries: DashMap<u64, Arc<ActiveConnectionEntry>>,
}

impl ConnectionRegistry {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn register(
        &self,
        protocol: &'static str,
        client: String,
        server_name: Option<String>,
        rule: String,
        target: String,
        parent_cancel: &CancellationToken,
    ) -> Arc<ActiveConnectionEntry> {
        let id = self.next_id.fetch_add(1, Ordering::Relaxed) + 1;
        let now_ms = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_millis() as u64)
            .unwrap_or(0);
        let entry = Arc::new(ActiveConnectionEntry {
            id,
            protocol,
            client,
            server_name,
            rule,
            target,
            bytes_tx: AtomicU64::new(0),
            bytes_rx: AtomicU64::new(0),
            started_unix_ms: now_ms,
            throttled: AtomicBool::new(false),
            cancel: parent_cancel.child_token(),
        });
        self.entries.insert(id, Arc::clone(&entry));
        entry
    }

    pub fn unregister(&self, id: u64) {
        self.entries.remove(&id);
    }

    pub fn kill(&self, id: u64) -> bool {
        if let Some((_, entry)) = self.entries.remove(&id) {
            entry.cancel.cancel();
            true
        } else {
            false
        }
    }

    pub fn len(&self) -> usize {
        self.entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    pub fn snapshot(&self) -> Vec<ConnectionSnapshot> {
        let now_ms = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_millis() as u64)
            .unwrap_or(0);
        let mut items: Vec<ConnectionSnapshot> = self
            .entries
            .iter()
            .map(|r| {
                let e = r.value();
                ConnectionSnapshot {
                    id: e.id,
                    protocol: e.protocol.to_string(),
                    client: e.client.clone(),
                    server_name: e.server_name.clone(),
                    rule: e.rule.clone(),
                    target: e.target.clone(),
                    bytes_tx: e.bytes_tx.load(Ordering::Relaxed),
                    bytes_rx: e.bytes_rx.load(Ordering::Relaxed),
                    started_unix_ms: e.started_unix_ms,
                    duration_ms: now_ms.saturating_sub(e.started_unix_ms),
                    throttled: e.throttled.load(Ordering::Relaxed),
                }
            })
            .collect();
        items.sort_by_key(|c| std::cmp::Reverse(c.id));
        items
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn registers_snapshots_and_kills_connection() {
        let reg = ConnectionRegistry::new();
        let root = CancellationToken::new();
        let e = reg.register(
            "tls",
            "1.2.3.4:5555".into(),
            Some("chatgpt.com".into()),
            "openai".into(),
            "chatgpt.com:443".into(),
            &root,
        );
        e.bytes_tx.fetch_add(1024, Ordering::Relaxed);
        let snap = reg.snapshot();
        assert_eq!(snap.len(), 1);
        assert_eq!(snap[0].bytes_tx, 1024);
        assert!(!e.cancel.is_cancelled());

        assert!(reg.kill(e.id));
        assert!(e.cancel.is_cancelled());
        assert!(reg.is_empty());
        assert!(!reg.kill(e.id));
    }
}
