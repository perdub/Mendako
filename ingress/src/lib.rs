pub mod auth;
pub mod certs;
pub mod config;
pub mod connections;
pub mod ech;
pub mod engine;
pub mod handlers;
pub mod mirror;
pub mod mitm;
pub mod protocol;
pub mod quic_mitm;
pub mod resolver;
pub mod roto_engine;
pub mod rules;
pub mod telemetry;
mod tls_policy;

use std::ffi::{c_char, c_void, CStr, CString};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::{OnceLock, RwLock};

use tracing_subscriber::layer::SubscriberExt;
use tracing_subscriber::reload;
use tracing_subscriber::util::SubscriberInitExt;
use tracing_subscriber::EnvFilter;

use crate::engine::EdgeEngine;
use crate::telemetry::{CallbackSink, EventCallbackFn, LogCallbackFn};

type FilterReloadHandle = reload::Handle<EnvFilter, tracing_subscriber::Registry>;

static TRACING_INIT: OnceLock<FilterReloadHandle> = OnceLock::new();
static GLOBAL_SINK: OnceLock<RwLock<CallbackSink>> = OnceLock::new();

pub struct EdgeHandle {
    engine: EdgeEngine,
}

fn build_env_filter(level: &str) -> EnvFilter {
    let normalized = match level.trim().to_ascii_lowercase().as_str() {
        "trace" => "trace",
        "debug" => "debug",
        "warn" | "warning" => "warn",
        "error" => "error",
        _ => "info",
    };
    let spec = format!(
        "mendako_ingress={normalized},hickory_resolver=warn,cranelift_jit=warn,cranelift_codegen=warn,info"
    );
    EnvFilter::try_new(spec).unwrap_or_else(|_| EnvFilter::new("info"))
}

pub fn update_log_level(level: &str) {
    if let Some(handle) = TRACING_INIT.get() {
        let _ = handle.reload(build_env_filter(level));
    }
}

fn ensure_tracing_initialized(sink: CallbackSink) {
    let lock = GLOBAL_SINK.get_or_init(|| RwLock::new(sink));
    if let Ok(mut w) = lock.write() {
        *w = sink;
    }

    TRACING_INIT.get_or_init(|| {
        let (filter_layer, reload_handle) = reload::Layer::new(build_env_filter("info"));
        let _ = tracing_subscriber::registry()
            .with(filter_layer)
            .with(ForwardLayer)
            .try_init();
        reload_handle
    });
}

fn clear_global_sink() {
    if let Some(lock) = GLOBAL_SINK.get()
        && let Ok(mut w) = lock.write()
    {
        *w = CallbackSink {
            log_cb: None,
            event_cb: None,
            user_data: 0,
        };
    }
}

struct ForwardLayer;

impl<S: tracing::Subscriber> tracing_subscriber::Layer<S> for ForwardLayer {
    fn on_event(
        &self,
        event: &tracing::Event<'_>,
        ctx: tracing_subscriber::layer::Context<'_, S>,
    ) {
        if let Some(lock) = GLOBAL_SINK.get()
            && let Ok(guard) = lock.read()
        {
            let inner = crate::telemetry::CallbackTracingLayer { sink: *guard };
            inner.on_event(event, ctx);
        }
    }
}

unsafe fn set_out_err(out_err: *mut *mut c_char, msg: &str) {
    if out_err.is_null() {
        return;
    }
    let sanitized = msg.replace('\0', " ");
    if let Ok(cstr) = CString::new(sanitized) {
        unsafe {
            *out_err = cstr.into_raw();
        }
    }
}

unsafe fn read_c_str<'a>(ptr: *const c_char) -> Result<&'a str, String> {
    if ptr.is_null() {
        return Err("Null string pointer passed across FFI".to_string());
    }
    unsafe { CStr::from_ptr(ptr) }
        .to_str()
        .map_err(|e| format!("Invalid UTF-8 string across FFI: {e}"))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_start(
    config_json: *const c_char,
    log_cb: Option<LogCallbackFn>,
    event_cb: Option<EventCallbackFn>,
    user_data: *mut c_void,
    out_err: *mut *mut c_char,
) -> *mut EdgeHandle {
    let res = catch_unwind(AssertUnwindSafe(|| {
        let json = unsafe { read_c_str(config_json) }?;
        let sink = CallbackSink {
            log_cb,
            event_cb,
            user_data: user_data as usize,
        };
        ensure_tracing_initialized(sink);
        let engine = EdgeEngine::start(json, sink)?;
        Ok::<EdgeHandle, String>(EdgeHandle { engine })
    }));

    match res {
        Ok(Ok(handle)) => Box::into_raw(Box::new(handle)),
        Ok(Err(msg)) => {
            clear_global_sink();
            unsafe { set_out_err(out_err, &msg) };
            std::ptr::null_mut()
        }
        Err(_) => {
            clear_global_sink();
            unsafe { set_out_err(out_err, "Rust panic caught in edge_start") };
            std::ptr::null_mut()
        }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_reload_config(
    handle: *mut EdgeHandle,
    config_json: *const c_char,
    out_err: *mut *mut c_char,
) -> i32 {
    if handle.is_null() {
        unsafe { set_out_err(out_err, "Null EdgeHandle") };
        return -1;
    }

    let res = catch_unwind(AssertUnwindSafe(|| {
        let json = unsafe { read_c_str(config_json) }?;
        let h = unsafe { &*handle };
        h.engine.reload(json)
    }));

    match res {
        Ok(Ok(())) => 0,
        Ok(Err(msg)) => {
            unsafe { set_out_err(out_err, &msg) };
            -1
        }
        Err(_) => {
            unsafe { set_out_err(out_err, "Rust panic caught in edge_reload_config") };
            -2
        }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_allow_client(
    handle: *mut EdgeHandle,
    ip_str: *const c_char,
    sni_or_null: *const c_char,
    ttl_secs: u64,
) -> i32 {
    if handle.is_null() {
        return -1;
    }

    let res = catch_unwind(AssertUnwindSafe(|| {
        let h = unsafe { &*handle };
        let ip = unsafe { read_c_str(ip_str) }?;
        let sni = if sni_or_null.is_null() {
            None
        } else {
            Some(unsafe { read_c_str(sni_or_null) }?)
        };
        h.engine
            .auth_store()
            .allow_client(&ip, sni.as_deref(), ttl_secs)
    }));

    match res {
        Ok(Ok(())) => 0,
        Ok(Err(_)) => -1,
        Err(_) => -2,
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_compute_ipv6_token(
    handle: *mut EdgeHandle,
    sni_or_null: *const c_char,
    unix_ts: u64,
) -> *mut c_char {
    if handle.is_null() {
        return std::ptr::null_mut();
    }

    let res = catch_unwind(AssertUnwindSafe(|| {
        let h = unsafe { &*handle };
        let sni = if sni_or_null.is_null() {
            None
        } else {
            unsafe { read_c_str(sni_or_null) }.ok()
        };
        h.engine
            .auth_store()
            .compute_ipv6_token(sni.as_deref(), unix_ts)
            .ok()
    }));

    match res {
        Ok(Some(ip)) => CString::new(ip)
            .map(CString::into_raw)
            .unwrap_or(std::ptr::null_mut()),
        _ => std::ptr::null_mut(),
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_compute_ipv4_target(
    handle: *mut EdgeHandle,
    sni_or_null: *const c_char,
    unix_ts: u64,
) -> *mut c_char {
    if handle.is_null() {
        return std::ptr::null_mut();
    }

    let res = catch_unwind(AssertUnwindSafe(|| {
        let h = unsafe { &*handle };
        let sni = if sni_or_null.is_null() {
            None
        } else {
            unsafe { read_c_str(sni_or_null) }.ok()
        };
        h.engine
            .auth_store()
            .compute_ipv4_target(sni.as_deref(), unix_ts)
            .ok()
    }));

    match res {
        Ok(Some(ip)) => CString::new(ip)
            .map(CString::into_raw)
            .unwrap_or(std::ptr::null_mut()),
        _ => std::ptr::null_mut(),
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_get_stats_json(handle: *mut EdgeHandle) -> *mut c_char {
    if handle.is_null() {
        return std::ptr::null_mut();
    }

    let res = catch_unwind(AssertUnwindSafe(|| {
        let h = unsafe { &*handle };
        let snap = h.engine.stats_snapshot();
        serde_json::to_string(&snap).ok()
    }));

    match res {
        Ok(Some(json)) => CString::new(json).map(CString::into_raw).unwrap_or(std::ptr::null_mut()),
        _ => std::ptr::null_mut(),
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_clear_cert_cache(handle: *mut EdgeHandle) -> i32 {
    if handle.is_null() {
        return -1;
    }
    let res = catch_unwind(AssertUnwindSafe(|| {
        let h = unsafe { &*handle };
        h.engine.clear_cert_cache()
    }));
    res.unwrap_or(-2)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_list_connections_json(handle: *mut EdgeHandle) -> *mut c_char {
    if handle.is_null() {
        return std::ptr::null_mut();
    }
    let res = catch_unwind(AssertUnwindSafe(|| {
        let h = unsafe { &*handle };
        h.engine.list_connections_json()
    }));
    match res {
        Ok(json) => CString::new(json).map(CString::into_raw).unwrap_or(std::ptr::null_mut()),
        Err(_) => std::ptr::null_mut(),
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_kill_connection(handle: *mut EdgeHandle, conn_id: u64) -> i32 {
    if handle.is_null() {
        return -1;
    }
    let res = catch_unwind(AssertUnwindSafe(|| {
        let h = unsafe { &*handle };
        h.engine.kill_connection(conn_id)
    }));
    res.unwrap_or(-2)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_set_connection_degradation(
    handle: *mut EdgeHandle,
    conn_id: u64,
    profile_json: *const c_char,
) -> i32 {
    if handle.is_null() {
        return -1;
    }
    let res = catch_unwind(AssertUnwindSafe(|| {
        let h = unsafe { &*handle };
        let json = match unsafe { read_c_str(profile_json) } {
            Ok(s) => s,
            Err(_) => return -3,
        };
        h.engine.set_connection_degradation(conn_id, json)
    }));
    res.unwrap_or(-2)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_get_roto_errors_json(handle: *mut EdgeHandle) -> *mut c_char {
    if handle.is_null() {
        return std::ptr::null_mut();
    }
    let res = catch_unwind(AssertUnwindSafe(|| {
        let h = unsafe { &*handle };
        h.engine.roto_errors_json()
    }));
    match res {
        Ok(json) => CString::new(json).map(CString::into_raw).unwrap_or(std::ptr::null_mut()),
        Err(_) => std::ptr::null_mut(),
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_generate_ech_key_json(
    public_name: *const c_char,
    config_id: u8,
    out_err: *mut *mut c_char,
) -> *mut c_char {
    let res = catch_unwind(AssertUnwindSafe(|| {
        let name = unsafe { read_c_str(public_name) }?;
        let key = crate::ech::generate_ech_key(name, config_id)?;
        serde_json::to_string(&key).map_err(|e| format!("Failed serializing ECH key JSON: {e}"))
    }));
    match res {
        Ok(Ok(json)) => CString::new(json).map(CString::into_raw).unwrap_or(std::ptr::null_mut()),
        Ok(Err(msg)) => {
            unsafe { set_out_err(out_err, &msg) };
            std::ptr::null_mut()
        }
        Err(_) => {
            unsafe { set_out_err(out_err, "Rust panic caught in edge_generate_ech_key_json") };
            std::ptr::null_mut()
        }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_stop(handle: *mut EdgeHandle) {
    if handle.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        let boxed = unsafe { Box::from_raw(handle) };
        boxed.engine.stop();
        clear_global_sink();
    }));
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn edge_free_string(ptr: *mut c_char) {
    if ptr.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| unsafe {
        let _ = CString::from_raw(ptr);
    }));
}
