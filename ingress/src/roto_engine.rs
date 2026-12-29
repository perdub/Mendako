use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, RwLock};

use dashmap::DashMap;
use regex::Regex;
use tracing::{info, warn};

use crate::rules::RotoScriptConfig;

const MAX_KV_KEYS: usize = 4096;

#[derive(Default)]
struct RotoHostState {
    kv: DashMap<String, String>,
    counters: DashMap<String, AtomicU64>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum RotoDecision {
    Allow,
    Block { script: String },
    Redirect { script: String, location: String },
    RewritePath { script: String, path: String },
}

struct CompiledRotoScript {
    id: String,
    name: String,
    priority: i32,
    source: String,
    host_regex: Regex,
    path_regex: Option<Regex>,
    allow_fn: Option<Arc<dyn Fn(String) -> bool + Send + Sync>>,
    rewrite_fn: Option<Arc<dyn Fn(String) -> String + Send + Sync>>,
}

#[derive(Default)]
struct RotoEngineState {
    scripts: Vec<Arc<CompiledRotoScript>>,
    errors: HashMap<String, String>,
}

/// Manages hot-reloadable JIT-compiled Roto scripts powered by `rama-roto`.
///
/// Supported optional script entrypoints (1-arg signature per `rama::roto::Program`):
/// - `fn allow(url: String) -> bool` — returning `false` blocks the request (403).
/// - `fn rewrite(url: String) -> String` — returning `http...` triggers 302 redirect,
///   returning `/...` rewrites the request path.
///
/// Registered host functions (shared across reloads):
/// - `kv_get(key: String) -> String`
/// - `kv_set(key: String, value: String) -> bool`
/// - `counter_inc(key: String) -> u64`
/// - `log_info(msg: String) -> bool`
#[derive(Clone, Default)]
pub struct RotoEngine {
    state: Arc<RwLock<RotoEngineState>>,
    host: Arc<RotoHostState>,
}

impl RotoEngine {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn reload(&self, configs: &[RotoScriptConfig]) {
        let prev_map: HashMap<String, Arc<CompiledRotoScript>> = self
            .state
            .read()
            .map(|g| g.scripts.iter().map(|s| (s.id.clone(), Arc::clone(s))).collect())
            .unwrap_or_default();

        let mut next_scripts: Vec<Arc<CompiledRotoScript>> = Vec::new();
        let mut next_errors: HashMap<String, String> = HashMap::new();

        for cfg in configs.iter().filter(|c| c.enabled) {
            let id = if cfg.id.trim().is_empty() {
                cfg.name.clone()
            } else {
                cfg.id.clone()
            };

            // Reuse already-compiled script if source and matchers are unchanged.
            if let Some(existing) = prev_map.get(&id)
                && existing.source == cfg.source
                && existing.host_regex.as_str() == cfg.host_pattern.trim()
                && existing.path_regex.as_ref().map(|r| r.as_str())
                    == cfg.path_pattern.as_deref().map(str::trim).filter(|s| !s.is_empty())
            {
                let mut cloned = existing.clone();
                if existing.priority != cfg.priority || existing.name != cfg.name {
                    cloned = Arc::new(CompiledRotoScript {
                        id: existing.id.clone(),
                        name: cfg.name.clone(),
                        priority: cfg.priority,
                        source: existing.source.clone(),
                        host_regex: existing.host_regex.clone(),
                        path_regex: existing.path_regex.clone(),
                        allow_fn: existing.allow_fn.clone(),
                        rewrite_fn: existing.rewrite_fn.clone(),
                    });
                }
                next_scripts.push(cloned);
                continue;
            }

            match compile_single(cfg, &id, &self.host) {
                Ok(compiled) => {
                    info!(script = %cfg.name, id = %id, "Compiled Roto JIT script");
                    next_scripts.push(Arc::new(compiled));
                }
                Err(err) => {
                    warn!(script = %cfg.name, id = %id, error = %err, "Failed compiling Roto script; keeping previous version if available");
                    next_errors.insert(id.clone(), err);
                    if let Some(existing) = prev_map.get(&id) {
                        next_scripts.push(Arc::clone(existing));
                    }
                }
            }
        }

        next_scripts.sort_by_key(|s| (s.priority, s.name.clone()));

        if let Ok(mut guard) = self.state.write() {
            guard.scripts = next_scripts;
            guard.errors = next_errors;
        }
    }

    pub fn errors_snapshot(&self) -> HashMap<String, String> {
        self.state
            .read()
            .map(|g| g.errors.clone())
            .unwrap_or_default()
    }

    pub fn eval_request(&self, host: &str, path: &str) -> RotoDecision {
        let scripts: Vec<Arc<CompiledRotoScript>> = match self.state.read() {
            Ok(g) => {
                if g.scripts.is_empty() {
                    return RotoDecision::Allow;
                }
                g.scripts.clone()
            }
            Err(_) => return RotoDecision::Allow,
        };

        let host_lc = host.trim().to_ascii_lowercase();
        let full_url = format!("https://{host_lc}{path}");

        for script in scripts {
            if !script.host_regex.is_match(&host_lc) {
                continue;
            }
            if let Some(path_re) = &script.path_regex
                && !path_re.is_match(path)
            {
                continue;
            }

            if let Some(allow_fn) = &script.allow_fn
                && !allow_fn(full_url.clone())
            {
                return RotoDecision::Block {
                    script: script.name.clone(),
                };
            }

            if let Some(rewrite_fn) = &script.rewrite_fn {
                let res = rewrite_fn(full_url.clone());
                let trimmed = res.trim();
                if trimmed.starts_with("http://") || trimmed.starts_with("https://") {
                    if trimmed != full_url {
                        return RotoDecision::Redirect {
                            script: script.name.clone(),
                            location: trimmed.to_string(),
                        };
                    }
                } else if trimmed.starts_with('/') && trimmed != path {
                    return RotoDecision::RewritePath {
                        script: script.name.clone(),
                        path: trimmed.to_string(),
                    };
                }
            }
        }

        RotoDecision::Allow
    }
}

fn compile_single(
    cfg: &RotoScriptConfig,
    id: &str,
    host_state: &Arc<RotoHostState>,
) -> Result<CompiledRotoScript, String> {
    let host_pat = cfg.host_pattern.trim();
    if host_pat.is_empty() {
        return Err("Host regex pattern is empty".to_string());
    }
    let host_regex = Regex::new(host_pat)
        .map_err(|e| format!("Invalid host regex '{host_pat}': {e}"))?;
    let path_regex = match cfg.path_pattern.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
        Some(p) => Some(Regex::new(p).map_err(|e| format!("Invalid path regex '{p}': {e}"))?),
        None => None,
    };

    let mut library = rama::roto::library()
        .map_err(|e| format!("Failed initializing rama-roto library: {e}"))?;

    let kv_for_get = Arc::clone(host_state);
    library
        .function(
            "kv_get(key)",
            "Read a string value from the shared in-memory Roto KV store (returns empty string if missing).",
            move |key: String| -> String {
                kv_for_get
                    .kv
                    .get(&key)
                    .map(|v| v.value().clone())
                    .unwrap_or_default()
            },
        )
        .map_err(|e| format!("Failed registering kv_get: {e}"))?;

    let kv_for_set = Arc::clone(host_state);
    library
        .function(
            "kv_set(key, value)",
            "Write a string value to the shared in-memory Roto KV store.",
            move |key: String, value: String| -> bool {
                if kv_for_set.kv.len() >= MAX_KV_KEYS && !kv_for_set.kv.contains_key(&key) {
                    return false;
                }
                kv_for_set.kv.insert(key, value);
                true
            },
        )
        .map_err(|e| format!("Failed registering kv_set: {e}"))?;

    let counters = Arc::clone(host_state);
    library
        .function(
            "counter_inc(key)",
            "Atomically increment and return a named counter in shared memory.",
            move |key: String| -> u64 {
                if counters.counters.len() >= MAX_KV_KEYS && !counters.counters.contains_key(&key) {
                    return 0;
                }
                let entry = counters
                    .counters
                    .entry(key)
                    .or_insert_with(|| AtomicU64::new(0));
                entry.fetch_add(1, Ordering::Relaxed) + 1
            },
        )
        .map_err(|e| format!("Failed registering counter_inc: {e}"))?;

    let script_label = cfg.name.clone();
    library
        .function(
            "log_info(msg)",
            "Emit an info log line from Roto into Mendako logs.",
            move |msg: String| -> bool {
                info!(roto_script = %script_label, message = %msg, "roto");
                true
            },
        )
        .map_err(|e| format!("Failed registering log_info: {e}"))?;

    let script_name = format!("{}.roto", id.replace('/', "_"));
    let mut program = library
        .compile_str(&script_name, cfg.source.clone())
        .map_err(|e| format!("Roto compile error: {e}"))?;

    let allow_fn = program
        .optional_function::<String, bool>("allow")
        .map_err(|e| format!("Invalid 'allow(String) -> bool' signature: {e}"))?
        .map(|f| Arc::new(f) as Arc<dyn Fn(String) -> bool + Send + Sync>);

    let rewrite_fn = program
        .optional_function::<String, String>("rewrite")
        .map_err(|e| format!("Invalid 'rewrite(String) -> String' signature: {e}"))?
        .map(|f| Arc::new(f) as Arc<dyn Fn(String) -> String + Send + Sync>);

    Ok(CompiledRotoScript {
        id: id.to_string(),
        name: cfg.name.clone(),
        priority: cfg.priority,
        source: cfg.source.clone(),
        host_regex,
        path_regex,
        allow_fn,
        rewrite_fn,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn compiles_and_evaluates_roto_allow_script() {
        let engine = RotoEngine::new();
        engine.reload(&[RotoScriptConfig {
            id: "s1".into(),
            name: "block-admin".into(),
            enabled: true,
            priority: 1,
            host_pattern: r"example\.com$".into(),
            path_pattern: None,
            source: "fn allow(url: String) -> bool { !url.contains(\"/admin\") }".into(),
        }]);
        assert!(engine.errors_snapshot().is_empty());
        assert_eq!(
            engine.eval_request("example.com", "/home"),
            RotoDecision::Allow
        );
        assert!(matches!(
            engine.eval_request("example.com", "/admin"),
            RotoDecision::Block { .. }
        ));
    }

    #[test]
    fn stateful_counter_and_kv_work_in_roto() {
        let engine = RotoEngine::new();
        engine.reload(&[RotoScriptConfig {
            id: "s2".into(),
            name: "stateful".into(),
            enabled: true,
            priority: 1,
            host_pattern: r"example\.com$".into(),
            path_pattern: None,
            source: r#"
                fn allow(url: String) -> bool {
                    let n = counter_inc("hits");
                    let _ = kv_set("last", url);
                    if n > 2 {
                        let _ = log_info("limit reached");
                        return false;
                    }
                    kv_get("last") != ""
                }
            "#
            .into(),
        }]);
        assert!(engine.errors_snapshot().is_empty(), "{:?}", engine.errors_snapshot());
        assert_eq!(engine.eval_request("example.com", "/1"), RotoDecision::Allow);
        assert_eq!(engine.eval_request("example.com", "/2"), RotoDecision::Allow);
        assert!(matches!(
            engine.eval_request("example.com", "/3"),
            RotoDecision::Block { .. }
        ));
    }

    #[test]
    fn keeps_previous_script_on_compile_error() {
        let engine = RotoEngine::new();
        engine.reload(&[RotoScriptConfig {
            id: "s1".into(),
            name: "good".into(),
            enabled: true,
            priority: 1,
            host_pattern: r"example\.com$".into(),
            path_pattern: None,
            source: "fn allow(url: String) -> bool { false }".into(),
        }]);
        assert!(matches!(
            engine.eval_request("example.com", "/"),
            RotoDecision::Block { .. }
        ));

        engine.reload(&[RotoScriptConfig {
            id: "s1".into(),
            name: "good".into(),
            enabled: true,
            priority: 1,
            host_pattern: r"example\.com$".into(),
            path_pattern: None,
            source: "fn allow(url: String) -> bool { BROKEN SYNTAX !!!".into(),
        }]);
        assert!(engine.errors_snapshot().contains_key("s1"));
        assert!(matches!(
            engine.eval_request("example.com", "/"),
            RotoDecision::Block { .. }
        ));
    }
}
