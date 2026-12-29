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
    pub degradation: std::sync::Mutex<DegradationProfile>,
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
            degradation: std::sync::Mutex::new(DegradationProfile::default()),
            cancel: parent_cancel.child_token(),
        });
        self.entries.insert(id, Arc::clone(&entry));
        entry
    }

    pub fn set_degradation(&self, id: u64, profile: DegradationProfile) -> bool {
        if let Some(entry) = self.entries.get(&id) {
            let active = profile.bandwidth_kbps > 0
                || profile.latency_ms > 0
                || profile.loss_pct > 0.0
                || profile.max_duration_sec > 0
                || profile.stall_after_bytes > 0;
            entry.throttled.store(active, Ordering::Relaxed);
            if let Ok(mut g) = entry.degradation.lock() {
                *g = profile;
            }
            true
        } else {
            false
        }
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

/// Applies configured latency, jitter, bandwidth cap, and stall threshold to an active chunk.
/// Returns `false` if the connection should be dropped/stalled immediately.
pub async fn apply_degradation(entry: &ActiveConnectionEntry, chunk_bytes: usize) -> bool {
    let profile = match entry.degradation.lock() {
        Ok(g) => g.clone(),
        Err(_) => return true,
    };

    if profile.max_duration_sec > 0 {
        let now_ms = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_millis() as u64)
            .unwrap_or(0);
        if now_ms.saturating_sub(entry.started_unix_ms) >= profile.max_duration_sec.saturating_mul(1_000) {
            return false;
        }
    }

    if profile.stall_after_bytes > 0 {
        let total = entry.bytes_tx.load(Ordering::Relaxed) + entry.bytes_rx.load(Ordering::Relaxed);
        if total >= profile.stall_after_bytes {
            return false;
        }
    }

    if profile.loss_pct > 0.0 {
        let sample = (next_degradation_rand() % 10_000) as f32 / 100.0;
        if profile.loss_pct >= 100.0 || sample < profile.loss_pct {
            return false;
        }
    }

    let mut delay_ms = profile.latency_ms;
    if profile.jitter_ms > 0 {
        let seed = next_degradation_rand();
        delay_ms = delay_ms.saturating_add(seed % (profile.jitter_ms + 1));
    }

    if profile.bandwidth_kbps > 0 && chunk_bytes > 0 {
        let bits = (chunk_bytes as u64).saturating_mul(8);
        let bw_delay_ms = bits / profile.bandwidth_kbps.max(1);
        delay_ms = delay_ms.saturating_add(bw_delay_ms.min(5_000));
    }

    if delay_ms > 0 {
        tokio::time::sleep(std::time::Duration::from_millis(delay_ms.min(10_000))).await;
    }

    true
}

fn next_degradation_rand() -> u64 {
    static STATE: AtomicU64 = AtomicU64::new(0);
    let mut s = STATE.load(Ordering::Relaxed);
    if s == 0 {
        s = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos() as u64)
            .unwrap_or(0x9e37_79b9_7f4a_7c15)
            | 1;
    }
    let mut x = s;
    x ^= x << 13;
    x ^= x >> 7;
    x ^= x << 17;
    STATE.store(x, Ordering::Relaxed);
    x
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn sets_degradation_and_enforces_stall_threshold() {
        let reg = ConnectionRegistry::new();
        let parent = CancellationToken::new();
        let entry = reg.register(
            "tls",
            "127.0.0.1:12345".into(),
            Some("example.com".into()),
            "test-rule".into(),
            "example.com:443".into(),
            &parent,
        );
        assert!(!entry.throttled.load(Ordering::Relaxed));
        assert!(reg.set_degradation(
            entry.id,
            DegradationProfile {
                stall_after_bytes: 100,
                ..Default::default()
            }
        ));
        assert!(entry.throttled.load(Ordering::Relaxed));
        entry.bytes_tx.store(50, Ordering::Relaxed);
        assert!(apply_degradation(&entry, 10).await);
        entry.bytes_rx.store(60, Ordering::Relaxed);
        assert!(!apply_degradation(&entry, 10).await);
    }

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
