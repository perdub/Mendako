use std::ffi::c_void;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;

use serde::Serialize;
use tokio::sync::mpsc;
use tracing::{Event, Level, Subscriber};
use tracing_subscriber::layer::Context;
use tracing_subscriber::Layer;

pub type LogCallbackFn = unsafe extern "C" fn(user_data: *mut c_void, level: u8, utf8_ptr: *const u8, len: usize);
pub type EventCallbackFn = unsafe extern "C" fn(user_data: *mut c_void, json_ptr: *const u8, len: usize);

#[derive(Clone, Copy)]
pub struct CallbackSink {
    pub log_cb: Option<LogCallbackFn>,
    pub event_cb: Option<EventCallbackFn>,
    pub user_data: usize, // stored as usize for Send + Sync
}

impl CallbackSink {
    pub fn emit_log(&self, level: u8, message: &str) {
        if let Some(cb) = self.log_cb {
            let bytes = message.as_bytes();
            unsafe {
                cb(self.user_data as *mut c_void, level, bytes.as_ptr(), bytes.len());
            }
        }
    }

    pub fn emit_event_json(&self, json: &str) {
        if let Some(cb) = self.event_cb {
            let bytes = json.as_bytes();
            unsafe {
                cb(self.user_data as *mut c_void, bytes.as_ptr(), bytes.len());
            }
        }
    }
}

#[derive(Debug, Default)]
pub struct EdgeStatsCounters {
    pub active_tcp_conns: AtomicU64,
    #[cfg(feature = "metrics")]
    pub total_tcp_conns: AtomicU64,
    #[cfg(feature = "metrics")]
    pub active_udp_sessions: AtomicU64,
    #[cfg(feature = "metrics")]
    pub total_udp_sessions: AtomicU64,
    #[cfg(feature = "metrics")]
    pub active_tunnels: AtomicU64,
    #[cfg(feature = "metrics")]
    pub route_drops: AtomicU64,
    #[cfg(feature = "metrics")]
    pub dropped_events: AtomicU64,
    #[cfg(feature = "metrics")]
    pub bytes_tx: AtomicU64,
    #[cfg(feature = "metrics")]
    pub bytes_rx: AtomicU64,
}

#[derive(Debug, Default, Serialize)]
pub struct EdgeStatsSnapshot {
    pub active_tcp_conns: u64,
    pub total_tcp_conns: u64,
    pub active_udp_sessions: u64,
    pub total_udp_sessions: u64,
    pub active_tunnels: u64,
    pub route_drops: u64,
    pub dropped_events: u64,
    pub bytes_tx: u64,
    pub bytes_rx: u64,
}

impl EdgeStatsCounters {
    #[inline]
    pub fn inc_tcp_conn(&self) {
        self.active_tcp_conns.fetch_add(1, Ordering::Relaxed);
        #[cfg(feature = "metrics")]
        self.total_tcp_conns.fetch_add(1, Ordering::Relaxed);
    }

    #[inline]
    pub fn dec_tcp_conn(&self) {
        self.active_tcp_conns.fetch_sub(1, Ordering::Relaxed);
    }

    #[inline]
    pub fn inc_udp_session(&self) {
        #[cfg(feature = "metrics")]
        self.active_udp_sessions.fetch_add(1, Ordering::Relaxed);
    }

    #[inline]
    pub fn dec_udp_session(&self) {
        #[cfg(feature = "metrics")]
        self.active_udp_sessions.fetch_sub(1, Ordering::Relaxed);
    }

    #[inline]
    pub fn inc_total_udp_sessions(&self) {
        #[cfg(feature = "metrics")]
        self.total_udp_sessions.fetch_add(1, Ordering::Relaxed);
    }

    #[inline]
    pub fn set_active_tunnels(&self, count: u64) {
        #[cfg(feature = "metrics")]
        self.active_tunnels.store(count, Ordering::Relaxed);
        #[cfg(not(feature = "metrics"))]
        let _ = count;
    }

    #[inline]
    pub fn inc_route_drop(&self) {
        #[cfg(feature = "metrics")]
        self.route_drops.fetch_add(1, Ordering::Relaxed);
    }

    #[inline]
    pub fn inc_dropped_event(&self) {
        #[cfg(feature = "metrics")]
        self.dropped_events.fetch_add(1, Ordering::Relaxed);
    }

    #[inline]
    pub fn add_bytes_tx(&self, bytes: u64) {
        #[cfg(feature = "metrics")]
        self.bytes_tx.fetch_add(bytes, Ordering::Relaxed);
        #[cfg(not(feature = "metrics"))]
        let _ = bytes;
    }

    #[inline]
    pub fn add_bytes_rx(&self, bytes: u64) {
        #[cfg(feature = "metrics")]
        self.bytes_rx.fetch_add(bytes, Ordering::Relaxed);
        #[cfg(not(feature = "metrics"))]
        let _ = bytes;
    }

    pub fn snapshot(&self) -> EdgeStatsSnapshot {
        #[cfg(feature = "metrics")]
        {
            EdgeStatsSnapshot {
                active_tcp_conns: self.active_tcp_conns.load(Ordering::Relaxed),
                total_tcp_conns: self.total_tcp_conns.load(Ordering::Relaxed),
                active_udp_sessions: self.active_udp_sessions.load(Ordering::Relaxed),
                total_udp_sessions: self.total_udp_sessions.load(Ordering::Relaxed),
                active_tunnels: self.active_tunnels.load(Ordering::Relaxed),
                route_drops: self.route_drops.load(Ordering::Relaxed),
                dropped_events: self.dropped_events.load(Ordering::Relaxed),
                bytes_tx: self.bytes_tx.load(Ordering::Relaxed),
                bytes_rx: self.bytes_rx.load(Ordering::Relaxed),
            }
        }
        #[cfg(not(feature = "metrics"))]
        {
            EdgeStatsSnapshot::default()
        }
    }
}

#[derive(Debug, Clone, Serialize)]
pub struct TrafficEvent {
    pub protocol: &'static str,
    pub client: String,
    pub server_name: Option<String>,
    pub has_ech: bool,
    pub target: String,
    pub rule: String,
    pub status: &'static str,
}

#[derive(Clone)]
pub struct TelemetryHub {
    pub counters: Arc<EdgeStatsCounters>,
    pub sink: CallbackSink,
    pub event_tx: mpsc::Sender<TrafficEvent>,
}

impl TelemetryHub {
    pub fn new(sink: CallbackSink) -> (Self, mpsc::Receiver<TrafficEvent>) {
        let (tx, rx) = mpsc::channel(1024);
        let hub = Self {
            counters: Arc::new(EdgeStatsCounters::default()),
            sink,
            event_tx: tx,
        };
        (hub, rx)
    }

    pub fn record_event(&self, event: TrafficEvent) {
        if self.event_tx.try_send(event).is_err() {
            self.counters.inc_dropped_event();
        }
    }
}

pub struct CallbackTracingLayer {
    pub sink: CallbackSink,
}

struct MessageVisitor {
    message: String,
    fields: Vec<String>,
}

impl tracing::field::Visit for MessageVisitor {
    fn record_debug(&mut self, field: &tracing::field::Field, value: &dyn std::fmt::Debug) {
        if field.name() == "message" {
            self.message = format!("{value:?}");
        } else {
            self.fields.push(format!("{}={:?}", field.name(), value));
        }
    }

    fn record_str(&mut self, field: &tracing::field::Field, value: &str) {
        if field.name() == "message" {
            self.message = value.to_string();
        } else {
            self.fields.push(format!("{}={}", field.name(), value));
        }
    }
}

impl<S: Subscriber> Layer<S> for CallbackTracingLayer {
    fn on_event(&self, event: &Event<'_>, _ctx: Context<'_, S>) {
        let level_num = match *event.metadata().level() {
            Level::ERROR => 4,
            Level::WARN => 3,
            Level::INFO => 2,
            Level::DEBUG => 1,
            Level::TRACE => 0,
        };

        let mut visitor = MessageVisitor {
            message: String::new(),
            fields: Vec::new(),
        };
        event.record(&mut visitor);

        let line = if visitor.fields.is_empty() {
            format!("[{}] {}", event.metadata().target(), visitor.message)
        } else {
            format!(
                "[{}] {} ({})",
                event.metadata().target(),
                visitor.message,
                visitor.fields.join(", ")
            )
        };

        self.sink.emit_log(level_num, &line);
    }
}
