#!/usr/bin/env python3
"""Standalone .NET GC analysis step for Mendako using dotnet-trace, dotnet-gcdump, and dotnet-dump."""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import signal
import statistics
import subprocess
import time
import uuid
from pathlib import Path
from typing import Any

from servers import cleanup_run_dir, collect_host_info, start_mendako, wait_for_http

PRESET_GC_PARAMS = {
    "quick": {"trace_secs": 8, "concurrency": 24},
    "balanced": {"trace_secs": 12, "concurrency": 32},
    "thorough": {"trace_secs": 15, "concurrency": 32},
    "full": {"trace_secs": 15, "concurrency": 32},
}


def resolve_diag_tool(name: str) -> str:
    found = shutil.which(name)
    if found:
        return found
    candidate = Path.home() / ".dotnet" / "tools" / name
    if candidate.exists():
        return str(candidate)
    raise FileNotFoundError(
        f"Diagnostic tool '{name}' not found in PATH or {Path.home() / '.dotnet' / 'tools'}."
    )


def build_diag_cmd(args: list[str], use_sudo: bool) -> list[str]:
    if use_sudo:
        return ["sudo", "-n", "-E", *args]
    return args


def can_use_sudo() -> bool:
    if os.geteuid() == 0:
        return False
    sudo = shutil.which("sudo")
    if not sudo:
        return False
    res = subprocess.run(["sudo", "-n", "true"], capture_output=True, text=True)
    return res.returncode == 0


def resolve_mendako_host_pid(inst: Any) -> int:
    """Resolve the host OS PID of the Mendako process (Docker container or local process)."""
    if getattr(inst, "process", None) is not None:
        return int(inst.process.pid)
    cid = getattr(inst, "container_id", None)
    if not cid:
        raise RuntimeError("Cannot resolve Mendako PID: neither process nor container_id is set.")
    out = subprocess.check_output(
        ["docker", "inspect", "-f", "{{.State.Pid}}", cid],
        text=True,
        timeout=15,
    ).strip()
    pid = int(out)
    if pid <= 0:
        raise RuntimeError(f"Mendako container {cid[:12]} is not running (State.Pid={pid}).")
    return pid


def wait_for_pid_socket(host_pid: int, container_id: str | None = None, timeout_s: float = 30.0) -> Path:
    """Wait for the runtime's default /tmp/dotnet-diagnostic-<pid>-*-socket to appear."""
    deadline = time.perf_counter() + timeout_s
    pattern = f"dotnet-diagnostic-{host_pid}-*-socket"
    tmp_dir = Path("/tmp")
    while time.perf_counter() < deadline:
        matches = sorted(tmp_dir.glob(pattern))
        if matches:
            return matches[0]
        time.sleep(0.1)
    if container_id:
        logs = subprocess.run(["docker", "logs", "--tail", "40", container_id], capture_output=True, text=True)
        print(f"Mendako container logs before socket timeout:\n{logs.stdout}\n{logs.stderr}", flush=True)
    raise TimeoutError(
        f"Diagnostic IPC socket matching /tmp/{pattern} did not appear within {timeout_s}s."
    )


def send_sigint(proc: subprocess.Popen[str], use_sudo: bool) -> None:
    """Send SIGINT cleanly to a running diagnostic tool (including sudo-wrapped children)."""
    if proc.poll() is not None:
        return
    if use_sudo:
        subprocess.run(["sudo", "-n", "pkill", "-INT", "-P", str(proc.pid)], capture_output=True)
        subprocess.run(["sudo", "-n", "kill", "-INT", str(proc.pid)], capture_output=True)
    else:
        proc.send_signal(signal.SIGINT)


def _hist_p99_ms(dist: list[dict[str, Any]]) -> float:
    buckets: list[tuple[float, int]] = []
    total = 0
    for item in dist:
        try:
            ms = float(item.get("latencyMs", 0.0))
            cnt = int(item.get("count", 0))
            if cnt > 0:
                buckets.append((ms, cnt))
                total += cnt
        except Exception:
            continue
    if total <= 0 or not buckets:
        return 0.0
    buckets.sort(key=lambda x: x[0])
    target = total * 0.99
    cum = 0
    prev_ms = 0.0
    for ms, cnt in buckets:
        if cum + cnt >= target:
            frac = (target - cum) / max(1, cnt)
            return prev_ms + frac * max(0.0, ms - prev_ms)
        cum += cnt
        prev_ms = ms
    return buckets[-1][0]


def parse_dnspyre_summary(stdout: str) -> dict[str, Any]:
    idx = stdout.find("{")
    if idx < 0:
        return {}
    try:
        data = json.loads(stdout[idx:])
    except json.JSONDecodeError:
        return {}
    total = int(data.get("totalRequests", 0) or 0)
    errors = int(data.get("totalErrors", 0) or 0)

    dur_s = float(data.get("benchmarkDurationSeconds") or 0.0)
    if dur_s <= 0.0:
        elapsed_ns = int(data.get("elapsed", 0) or 0)
        if elapsed_ns > 0:
            dur_s = elapsed_ns / 1_000_000_000.0

    qps = float(data.get("queriesPerSecond") or 0.0)
    if qps <= 0.0 and dur_s > 0.0 and total > 0:
        qps = total / dur_s

    lat_stats = data.get("latencyStats") or {}
    p99_ms = 0.0
    for k in ("p99Ms", "p99"):
        if lat_stats.get(k) is not None:
            p99_ms = float(lat_stats[k])
            break
    if p99_ms <= 0.0:
        legacy_lat = data.get("latency") or {}
        if legacy_lat.get("p99"):
            p99_ms = float(legacy_lat["p99"]) / 1_000_000.0
    if p99_ms <= 0.0:
        dist = data.get("latencyDistribution") or []
        if isinstance(dist, list) and dist:
            p99_ms = _hist_p99_ms(dist)

    return {
        "total_requests": total,
        "total_errors": errors,
        "duration_s": round(dur_s, 2),
        "qps": round(qps, 2),
        "p99_ms": round(p99_ms, 3),
    }


def _load_counters_json_resilient(text: str) -> Any:
    """Load `dotnet-counters --format json` output, recovering cleanly if truncated at EOF."""
    stripped = text.strip()
    if not stripped:
        return {}
    try:
        return json.loads(stripped)
    except json.JSONDecodeError:
        pass

    # If SIGINT truncated the JSON mid-event, trim back to the last complete event object.
    last_sep = stripped.rfind("},")
    if last_sep > 0:
        candidate = stripped[: last_sep + 1] + "]}"
        try:
            return json.loads(candidate)
        except json.JSONDecodeError:
            pass

    decoder = json.JSONDecoder()
    events: list[dict[str, Any]] = []
    idx = stripped.find('"Events"')
    arr_start = stripped.find("[", idx if idx >= 0 else 0)
    pos = arr_start + 1 if arr_start >= 0 else 0
    while pos < len(stripped):
        nxt = stripped.find("{", pos)
        if nxt < 0:
            break
        try:
            obj, end = decoder.raw_decode(stripped, nxt)
            if isinstance(obj, dict):
                events.append(obj)
            pos = end
        except json.JSONDecodeError:
            pos = nxt + 1
    return {"Events": events}


def _extract_unit_from_name(name: str, explicit_unit: str) -> str:
    if explicit_unit:
        return explicit_unit
    m = re.search(r"\(([^()]+)\)\s*$", name)
    return m.group(1).strip() if m else ""


def parse_dotnet_counters_json(path: Path) -> dict[str, Any]:
    """Parse `dotnet-counters collect --format json` output into counter summaries and timelines."""
    if not path.exists():
        return {}
    raw = _load_counters_json_resilient(path.read_text(encoding="utf-8", errors="ignore"))

    if isinstance(raw, dict):
        events = raw.get("Events") or raw.get("events") or raw.get("Counters") or []
    elif isinstance(raw, list):
        events = raw
    else:
        events = []

    series: dict[str, list[tuple[float, float]]] = {}
    units: dict[str, str] = {}
    display_names: dict[str, str] = {}
    t0: float | None = None

    for ev in events:
        if not isinstance(ev, dict):
            continue
        name = str(ev.get("name") or ev.get("Name") or ev.get("displayName") or ev.get("DisplayName") or "").strip()
        if not name:
            continue
        val_raw = ev.get("value") if "value" in ev else ev.get("Value")
        if val_raw is None:
            continue
        try:
            val = float(val_raw)
        except (TypeError, ValueError):
            continue

        tags = str(ev.get("tags") or ev.get("Tags") or "").strip()
        ts_str = str(ev.get("timestamp") or ev.get("Timestamp") or "")
        t_rel = float(len(series.get(f"{name.lower()} [{tags.lower()}]" if tags else name.lower(), [])))
        if ts_str:
            try:
                from datetime import datetime
                ts_norm = ts_str.rstrip("Z")
                if "." in ts_norm:
                    head, frac = ts_norm.split(".", 1)
                    if "+" in frac:
                        f_part, tz_part = frac.split("+", 1)
                        ts_norm = f"{head}.{f_part[:6]}+{tz_part}"
                    else:
                        ts_norm = f"{head}.{frac[:6]}"
                dt = datetime.fromisoformat(ts_norm)
                ts_sec = dt.timestamp()
                if t0 is None:
                    t0 = ts_sec
                t_rel = max(0.0, ts_sec - t0)
            except Exception:
                pass

        key = f"{name.lower()} [{tags.lower()}]" if tags else name.lower()
        series.setdefault(key, []).append((round(t_rel, 2), val))
        if key not in units:
            units[key] = _extract_unit_from_name(name, str(ev.get("unit") or ev.get("Unit") or ""))
        if key not in display_names:
            base_disp = str(ev.get("displayName") or ev.get("DisplayName") or name)
            display_names[key] = f"{base_disp} [{tags}]" if tags else base_disp

    summary_counters: dict[str, Any] = {}
    for key, pts in series.items():
        vals = [v for _, v in pts]
        summary_counters[key] = {
            "display_name": display_names.get(key, key),
            "unit": units.get(key, ""),
            "samples": len(vals),
            "min": round(min(vals), 3),
            "mean": round(sum(vals) / len(vals), 3),
            "max": round(max(vals), 3),
            "last": round(vals[-1], 3),
        }

    # Build clean timeline arrays for key counters (supporting both legacy DisplayNames and .NET OTel names)
    def pick_series(*candidates: str, scale: float = 1.0) -> list[list[float]]:
        for cand in candidates:
            for k, pts in series.items():
                if cand in k:
                    return [[t, round(v * scale, 3)] for t, v in pts]
        return []

    alloc_tl = pick_series("allocation rate", "alloc-rate", "dotnet.gc.heap.total_allocated")
    time_in_gc_tl = pick_series("% time in gc", "time-in-gc")
    if not time_in_gc_tl:
        time_in_gc_tl = pick_series("dotnet.gc.pause.time", scale=100.0)

    cpu_tl = pick_series("cpu usage", "cpu-usage")
    if not cpu_tl:
        cpu_user = pick_series("dotnet.process.cpu.time", scale=1.0) if not any("cpu.mode=" in k for k in series) else []
        user_pts = [pts for k, pts in series.items() if "dotnet.process.cpu.time" in k and "cpu.mode=user" in k]
        sys_pts = [pts for k, pts in series.items() if "dotnet.process.cpu.time" in k and "cpu.mode=system" in k]
        cpu_cnt_pts = [pts for k, pts in series.items() if "dotnet.process.cpu.count" in k]
        cpu_count = max(1.0, float(cpu_cnt_pts[0][-1][1])) if cpu_cnt_pts and cpu_cnt_pts[0] else 1.0
        if user_pts:
            u_list = user_pts[0]
            s_list = sys_pts[0] if sys_pts else []
            for idx, (t, u_val) in enumerate(u_list):
                s_val = s_list[idx][1] if idx < len(s_list) else 0.0
                cpu_tl.append([t, round(((u_val + s_val) / cpu_count) * 100.0, 2)])
        elif cpu_user:
            cpu_tl = cpu_user

    heap_tl = pick_series("gc heap size", "gc-heap-size")
    if not heap_tl:
        gen_series = [pts for k, pts in series.items() if "dotnet.gc.last_collection.heap.size" in k]
        if gen_series:
            min_len = min(len(pts) for pts in gen_series)
            for idx in range(min_len):
                t = gen_series[0][idx][0]
                total_mb = sum(pts[idx][1] for pts in gen_series) / (1024.0 * 1024.0)
                heap_tl.append([t, round(total_mb, 3)])

    ws_tl = pick_series("working set", "working-set")
    if not ws_tl:
        ws_tl = pick_series("dotnet.process.memory.working_set", scale=1.0 / (1024.0 * 1024.0))

    return {
        "counters": summary_counters,
        "timelines": {
            "alloc_rate_b_s": alloc_tl,
            "gc_heap_mb": heap_tl,
            "time_in_gc_pct": time_in_gc_tl,
            "cpu_usage_pct": cpu_tl,
            "working_set_mb": ws_tl,
            "gen0_gc_count": pick_series("gen 0 gc count", "gen-0-gc-count")
            or [
                [t, round(v, 3)]
                for k, pts in series.items()
                if "dotnet.gc.collections" in k and "gc.heap.generation=gen0" in k
                for t, v in pts
            ],
            "gen1_gc_count": pick_series("gen 1 gc count", "gen-1-gc-count")
            or [
                [t, round(v, 3)]
                for k, pts in series.items()
                if "dotnet.gc.collections" in k and "gc.heap.generation=gen1" in k
                for t, v in pts
            ],
            "gen2_gc_count": pick_series("gen 2 gc count", "gen-2-gc-count")
            or [
                [t, round(v, 3)]
                for k, pts in series.items()
                if "dotnet.gc.collections" in k and "gc.heap.generation=gen2" in k
                for t, v in pts
            ],
        },
    }


def parse_trace_topn(text: str) -> list[dict[str, Any]]:
    """Parse `dotnet-trace report <file> topN` output into ranked CPU hotspot entries."""
    lines = text.splitlines()
    # Detect column order from header (`Exclusive` vs `Inclusive`)
    first_col = "exclusive"
    for line in lines[:10]:
        low = line.lower()
        if "exclusive" in low and "inclusive" in low:
            # Use rfind so "Top 50 Functions (Exclusive)" in the title doesn't shadow column headers.
            first_col = "inclusive" if low.rfind("inclusive") < low.rfind("exclusive") else "exclusive"
            break

    row_re = re.compile(
        r"^\s*(\d+)\.\s+(.+?)\s+(\d+(?:\.\d+)?)%(?:\s*\(([\d,]+)\))?\s+(\d+(?:\.\d+)?)%(?:\s*\(([\d,]+)\))?\s*$"
    )
    items: list[dict[str, Any]] = []
    for line in lines:
        m = row_re.match(line)
        if not m:
            continue
        rank = int(m.group(1))
        fn = m.group(2).strip()
        p1 = float(m.group(3))
        s1 = int(m.group(4).replace(",", "")) if m.group(4) else 0
        p2 = float(m.group(5))
        s2 = int(m.group(6).replace(",", "")) if m.group(6) else 0
        if first_col == "inclusive":
            inc_pct, inc_samples, exc_pct, exc_samples = p1, s1, p2, s2
        else:
            exc_pct, exc_samples, inc_pct, inc_samples = p1, s1, p2, s2
        items.append(
            {
                "rank": rank,
                "function": fn,
                "exclusive_pct": exc_pct,
                "exclusive_samples": exc_samples,
                "inclusive_pct": inc_pct,
                "inclusive_samples": inc_samples,
            }
        )
    return items


def parse_gcdump_report(text: str) -> dict[str, Any]:
    """Parse `dotnet-gcdump report` table (`Size (Bytes)  Count  Type`)."""
    items: list[dict[str, Any]] = []
    total_bytes = 0
    total_count = 0
    row_re = re.compile(r"^\s*([\d,]+)\s+([\d,]+)\s+(.+?)\s*$")
    for line in text.splitlines():
        if line.strip().startswith("Total "):
            continue
        m = row_re.match(line)
        if not m:
            continue
        size_b = int(m.group(1).replace(",", ""))
        cnt = int(m.group(2).replace(",", ""))
        type_name = m.group(3).strip()
        if type_name in ("Type", "====") or type_name == "Free":
            continue
        total_bytes += size_b
        total_count += cnt
        items.append(
            {
                "type": type_name,
                "bytes": size_b,
                "mb": round(size_b / (1024.0 * 1024.0), 3),
                "count": cnt,
            }
        )
    items.sort(key=lambda r: r["bytes"], reverse=True)
    return {
        "total_bytes": total_bytes,
        "total_mb": round(total_bytes / (1024.0 * 1024.0), 3),
        "total_objects": total_count,
        "top_types": items[:100],
    }


def parse_dump_analyze(text: str) -> dict[str, Any]:
    """Parse `eeheap -gc`, `dumpheap -stat`, and `clrthreads` output from `dotnet-dump analyze`."""
    gc_heap_bytes = 0
    m_total = re.search(r"GC\s+(?:Allocated\s+)?Heap Size:\s*Size:\s*0x[0-9a-fA-F]+\s*\(([\d,]+)\)\s*bytes", text)
    if m_total:
        gc_heap_bytes = int(m_total.group(1).replace(",", ""))

    thread_count = 0
    m_threads = re.search(r"ThreadCount:\s*(\d+)", text)
    if m_threads:
        thread_count = int(m_threads.group(1))

    gen0_bytes = 0
    gen1_bytes = 0
    gen2_bytes = 0
    loh_bytes = 0
    poh_bytes = 0

    seg_re = re.compile(
        r"^\s*(?:0x)?[0-9a-fA-F]{8,}\s+(?:0x)?([0-9a-fA-F]{8,})\s+(?:0x)?([0-9a-fA-F]{8,})",
    )
    gen_label_re = re.compile(r"^\s*generation\s+([012])\s*:\s*$", re.IGNORECASE)
    gen_start_re = re.compile(
        r"^\s*generation\s+([012])\s+starts at\s+(?:0x)?([0-9a-fA-F]+)", re.IGNORECASE
    )

    lines = text.splitlines()
    cur_section: str | None = None
    gen_starts: dict[int, int] = {}

    for line in lines:
        low = line.strip().lower()
        if low.startswith("heap "):
            cur_section = None
            gen_starts = {}
            continue
        ml = gen_label_re.match(line)
        if ml:
            cur_section = f"gen{ml.group(1)}"
            continue
        mg = gen_start_re.match(line)
        if mg:
            gen_starts[int(mg.group(1))] = int(mg.group(2), 16)
            continue
        if "nongc heap" in low:
            cur_section = "nongc"
            continue
        if "large object heap" in low:
            cur_section = "loh"
            continue
        if "pinned object heap" in low:
            cur_section = "poh"
            continue
        if "gc heap size:" in low or "gc allocated heap size:" in low or low.startswith("statistics:"):
            cur_section = None
            continue

        ms = seg_re.match(line)
        if ms:
            begin = int(ms.group(1), 16)
            allocated = int(ms.group(2), 16)
            size = max(0, allocated - begin)
            if cur_section == "gen0":
                gen0_bytes += size
            elif cur_section == "gen1":
                gen1_bytes += size
            elif cur_section == "gen2":
                gen2_bytes += size
            elif cur_section == "loh":
                loh_bytes += size
            elif cur_section == "poh":
                poh_bytes += size
            elif cur_section == "nongc":
                continue
            elif gen_starts and begin <= gen_starts.get(0, 0) <= allocated:
                g2_start = gen_starts.get(2, begin)
                g1_start = gen_starts.get(1, g2_start)
                g0_start = gen_starts.get(0, g1_start)
                gen2_bytes += max(0, g1_start - g2_start)
                gen1_bytes += max(0, g0_start - g1_start)
                gen0_bytes += max(0, allocated - g0_start)
            elif gen_starts:
                gen2_bytes += size

    dumpheap_types: list[dict[str, Any]] = []
    dh_re = re.compile(r"^\s*([0-9a-fA-F]{8,16})\s+([\d,]+)\s+([\d,]+)\s+(.+?)\s*$")
    for line in lines:
        md = dh_re.match(line)
        if md:
            mt = md.group(1).strip()
            cnt = int(md.group(2).replace(",", ""))
            sz = int(md.group(3).replace(",", ""))
            name = md.group(4).strip()
            if name == "Free":
                continue
            dumpheap_types.append(
                {
                    "mt": mt,
                    "type": name,
                    "bytes": sz,
                    "mb": round(sz / (1024.0 * 1024.0), 3),
                    "count": cnt,
                }
            )
    dumpheap_types.sort(key=lambda r: r["bytes"], reverse=True)

    return {
        "gc_heap_bytes": gc_heap_bytes,
        "gc_heap_mb": round(gc_heap_bytes / (1024.0 * 1024.0), 3),
        "gen0_mb": round(gen0_bytes / (1024.0 * 1024.0), 3),
        "gen1_mb": round(gen1_bytes / (1024.0 * 1024.0), 3),
        "gen2_mb": round(gen2_bytes / (1024.0 * 1024.0), 3),
        "loh_mb": round(loh_bytes / (1024.0 * 1024.0), 3),
        "poh_mb": round(poh_bytes / (1024.0 * 1024.0), 3),
        "thread_count": thread_count,
        "dumpheap_top_types": dumpheap_types[:100],
    }


def _shorten_type_name(name: str) -> str:
    """Compact long generic/namespace type names for readable GC root chains."""
    cleaned = re.sub(r"`\d+\[\[.*?\]\]", "<...>", name)
    cleaned = re.sub(r"`\d+\[[^\]]*\]", "<...>", cleaned)
    cleaned = re.sub(r"`\d+", "", cleaned)
    cleaned = re.sub(r"<[^>]{24,}>", "<...>", cleaned)
    for prefix in (
        "Mendako.Scripts.Default.Dns.",
        "Mendako.Services.Dns.",
        "Mendako.Services.",
        "Mendako.Dns.Filtering.",
        "Mendako.Dns.",
        "System.Collections.Concurrent.",
        "System.Collections.Generic.",
        "System.Collections.Frozen.",
        "ARSoft.Tools.Net.Dns.",
        "ARSoft.Tools.Net.",
    ):
        if cleaned.startswith(prefix):
            return cleaned[len(prefix):]
    return cleaned


def _summarize_gcroot_block(block: str) -> list[str]:
    """Extract concise root-to-object chains from one `gcroot <addr>` output block."""
    if "Found 0 unique roots" in block:
        return []

    chains: list[str] = []
    cur_root: str | None = None
    cur_nodes: list[str] = []

    def flush() -> None:
        nonlocal cur_nodes
        if not cur_nodes:
            return
        compact: list[str] = []
        for node in cur_nodes:
            short = _shorten_type_name(node)
            if not compact or compact[-1] != short:
                compact.append(short)
        # Keep root tag + most meaningful chain steps (first + last 3)
        if len(compact) > 4:
            compact = [compact[0], "...", *compact[-3:]]
        prefix = f"[{cur_root}] " if cur_root else ""
        chain_str = prefix + " -> ".join(compact)
        if chain_str not in chains:
            chains.append(chain_str)
        cur_nodes = []

    arrow_re = re.compile(r"^\s*->\s*(?:0x)?[0-9a-fA-F]+\s+(.+?)\s*$")
    thread_frame_re = re.compile(r"^\s*(?:0x)?[0-9a-fA-F]+\s+(?:0x)?[0-9a-fA-F]+\s+(.+?)\s*$")

    for line in block.splitlines():
        stripped = line.strip()
        if not stripped or stripped.startswith("Caching GC roots") or stripped.startswith("Found "):
            continue
        if stripped.startswith("HandleTable:"):
            flush()
            cur_root = "Handle"
            continue
        if stripped.startswith("Thread "):
            flush()
            cur_root = stripped.rstrip(":")
            continue
        if "(pinned handle)" in stripped.lower():
            cur_root = "Pinned"
            continue
        if "(strong handle)" in stripped.lower():
            cur_root = "StrongHandle"
            continue
        if "(async pinned handle)" in stripped.lower():
            cur_root = "AsyncPinned"
            continue
        if "(static" in stripped.lower():
            cur_root = "Static"

        m_arrow = arrow_re.match(line)
        if m_arrow:
            raw_type = m_arrow.group(1).strip()
            raw_type = re.sub(r"\s*\([^)]*handle\)\s*$", "", raw_type, flags=re.IGNORECASE).strip()
            if raw_type:
                cur_nodes.append(raw_type)
            continue

        if cur_root and cur_root.startswith("Thread"):
            m_tf = thread_frame_re.match(line)
            if m_tf:
                frame = m_tf.group(1).strip()
                # Extract class.method up to '('
                frame = frame.split("(", 1)[0].strip()
                if frame:
                    cur_nodes.append(frame)

    flush()
    return chains


def resolve_object_usage_with_gcroot(
    dump_bin: str,
    dmp_path: Path,
    live_types: list[dict[str, Any]],
    dumpheap_types: list[dict[str, Any]],
    total_live_bytes: int,
    gc_dir: Path,
) -> list[dict[str, Any]]:
    """Find sample object addresses for top consuming types and trace their GC roots."""
    mt_by_type = {t["type"]: t for t in dumpheap_types if t.get("mt")}

    # Prefer full exact SOS `dumpheap -stat` list when available (gcdump strips namespaces and aggregates <1KB buckets).
    base_list = dumpheap_types if dumpheap_types else live_types
    selected: list[dict[str, Any]] = []
    seen_types: set[str] = set()

    for entry in base_list:
        tname = entry["type"]
        if tname in seen_types or tname not in mt_by_type:
            continue
        if len(selected) < 50:
            selected.append(entry)
            seen_types.add(tname)

    for entry in base_list:
        tname = entry["type"]
        if tname in seen_types or tname not in mt_by_type:
            continue
        if tname.startswith(("Mendako.", "ARSoft.")) and len(selected) < 60:
            selected.append(entry)
            seen_types.add(tname)

    if not selected:
        return []

    # Pass 2: gather sample object addresses via `dumpheap -mt <MT>` in one session
    mt_cmds: list[str] = []
    for entry in selected:
        mt = mt_by_type[entry["type"]]["mt"]
        mt_cmds.extend(["-c", f"dumpheap -mt {mt}"])
    mt_cmds.extend(["-c", "exit"])

    mt_res = subprocess.run(
        [dump_bin, "analyze", str(dmp_path), *mt_cmds],
        capture_output=True,
        text=True,
        timeout=300,
    )
    mt_out = mt_res.stdout or ""
    sections = mt_out.split("Statistics:")

    obj_row_re = re.compile(r"^\s*(?:0x)?([0-9a-fA-F]{8,16})\s+(?:0x)?[0-9a-fA-F]{8,16}\s+([\d,]+)\s*$")
    sampled_addrs: list[tuple[str, list[str]]] = []

    for idx, entry in enumerate(selected):
        tname = entry["type"]
        sec = sections[idx] if idx < len(sections) else ""
        objs: list[tuple[str, int]] = []
        for line in sec.splitlines():
            m = obj_row_re.match(line)
            if m:
                objs.append((m.group(1), int(m.group(2).replace(",", ""))))

        picks: list[str] = []
        if objs:
            largest_addr = max(objs, key=lambda o: o[1])[0]
            first_addr = objs[0][0]
            mid_addr = objs[len(objs) // 2][0]
            for a in (largest_addr, mid_addr, first_addr):
                if a not in picks:
                    picks.append(a)
        sampled_addrs.append((tname, picks[:2]))

    # Pass 3: run `gcroot <addr>` for all picked addresses in one session (caches root graph once)
    flat_queries: list[tuple[str, str]] = []
    gcroot_cmds: list[str] = []
    for tname, addrs in sampled_addrs:
        for addr in addrs:
            flat_queries.append((tname, addr))
            gcroot_cmds.extend(["-c", f"gcroot {addr}"])

    chains_by_type: dict[str, list[str]] = {e["type"]: [] for e in selected}
    if gcroot_cmds:
        gcroot_cmds.extend(["-c", "exit"])
        root_res = subprocess.run(
            [dump_bin, "analyze", str(dmp_path), *gcroot_cmds],
            capture_output=True,
            text=True,
            timeout=420,
        )
        root_out = root_res.stdout + ("\n" + root_res.stderr if root_res.stderr else "")
        (gc_dir / "gc_roots.txt").write_text(root_out, encoding="utf-8")

        # Split output by `Found <N> unique roots...` terminators
        blocks = re.split(r"(Found\s+\d+\s+unique roots[^\n]*)", root_out)
        merged_blocks: list[str] = []
        for i in range(0, len(blocks) - 1, 2):
            merged_blocks.append(blocks[i] + blocks[i + 1])

        for idx, (tname, _addr) in enumerate(flat_queries):
            if idx >= len(merged_blocks):
                break
            found_chains = _summarize_gcroot_block(merged_blocks[idx])
            for c in found_chains:
                if c not in chains_by_type[tname]:
                    chains_by_type[tname].append(c)

    denom = max(1, total_live_bytes)
    report: list[dict[str, Any]] = []
    for entry in selected:
        tname = entry["type"]
        dh = mt_by_type.get(tname, {})
        live_b = int(entry.get("bytes", 0))
        live_cnt = int(entry.get("count", 0))
        chains = chains_by_type.get(tname, [])
        where_used = "; ".join(chains[:2]) if chains else "Ephemeral / unrooted (awaiting GC)"
        report.append(
            {
                "type": tname,
                "count": live_cnt,
                "bytes": live_b,
                "mb": round(live_b / (1024.0 * 1024.0), 3),
                "pct_of_live_heap": round((live_b / denom) * 100.0, 2),
                "dumpheap_count": int(dh.get("count", live_cnt)),
                "dumpheap_mb": float(dh.get("mb", round(live_b / (1024.0 * 1024.0), 3))),
                "gc_roots": chains[:4],
                "where_used": where_used,
            }
        )
    return report


def write_consumption_markdown(
    summary: dict[str, Any],
    out_path: Path,
) -> None:
    lines = [
        "# Mendako .NET Heap Consumption & Usage Report",
        "",
        f"- **Timestamp (UTC)**: `{summary.get('timestamp_utc', '?')}`",
        f"- **Preset**: `{summary.get('preset', '?')}` | **Trace Load**: `{summary.get('load', {}).get('qps', 0):,.0f} RPS`",
        f"- **Live Managed Heap (`dotnet-gcdump`)**: `{summary.get('dotnet_gcdump', {}).get('total_mb', 0):.2f} MB` (`{summary.get('dotnet_gcdump', {}).get('total_objects', 0):,}` objects)",
        f"- **CLR GC Segments (`dotnet-dump eeheap -gc`)**: Total `{summary.get('dotnet_dump', {}).get('gc_heap_mb', 0):.2f} MB` "
        f"(Gen0 `{summary.get('dotnet_dump', {}).get('gen0_mb', 0):.2f}`, "
        f"Gen1 `{summary.get('dotnet_dump', {}).get('gen1_mb', 0):.2f}`, "
        f"Gen2 `{summary.get('dotnet_dump', {}).get('gen2_mb', 0):.2f}`, "
        f"LOH `{summary.get('dotnet_dump', {}).get('loh_mb', 0):.2f}`, "
        f"POH `{summary.get('dotnet_dump', {}).get('poh_mb', 0):.2f}` MB)",
        "",
        "## Object Consumption & Where Used (`gcroot`)",
        "",
        "| Managed Type | Objects | Memory (MB / %) | Where Used (GC Root Retention Chain) |",
        "| --- | ---: | ---: | --- |",
    ]
    for item in summary.get("consumption_report", []):
        lines.append(
            f"| `{item['type']}` | {item['count']:,} | {item['mb']:.3f} MB ({item['pct_of_live_heap']:.1f}%) | {item['where_used']} |"
        )
    cpu_exc = (summary.get("cpu_profile") or {}).get("top_exclusive") or []
    if cpu_exc:
        lines.extend(
            [
                "",
                "## CPU Hotspots (`dotnet-trace report topN` — Exclusive Self Time)",
                "",
                "| # | Method | Exclusive % | Inclusive % | Samples (Exc / Inc) |",
                "| ---: | --- | ---: | ---: | ---: |",
            ]
        )
        for row in cpu_exc:
            lines.append(
                f"| {row['rank']} | `{row['function']}` | {row['exclusive_pct']:.2f}% | {row['inclusive_pct']:.2f}% | {row['exclusive_samples']:,} / {row['inclusive_samples']:,} |"
            )
    out_path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def _mean_std(vals: list[float]) -> tuple[float, float]:
    if not vals:
        return 0.0, 0.0
    m = statistics.mean(vals)
    s = statistics.stdev(vals) if len(vals) > 1 else 0.0
    return round(m, 3), round(s, 3)


def aggregate_gc_cpu_passes(passes: list[dict[str, Any]], preset: str, trace_secs: int) -> dict[str, Any]:
    """Aggregate 3 independent GC/CPU diagnostic passes into mean ± std summaries."""
    last = passes[-1]
    if len(passes) == 1:
        last["repeats"] = 1
        return last

    def agg_load(loads: list[dict[str, Any]]) -> dict[str, Any]:
        if not loads:
            return {}
        req_m, _ = _mean_std([float(x.get("total_requests", 0)) for x in loads])
        dur_m, _ = _mean_std([float(x.get("duration_s", 0)) for x in loads])
        qps_m, qps_s = _mean_std([float(x.get("qps", 0)) for x in loads])
        p99_m, _ = _mean_std([float(x.get("p99_ms", 0)) for x in loads])
        return {
            "total_requests": round(req_m),
            "total_errors": sum(int(x.get("total_errors", 0)) for x in loads),
            "duration_s": round(dur_m, 2),
            "qps": round(qps_m, 2),
            "qps_std": round(qps_s, 2),
            "p99_ms": round(p99_m, 3),
        }

    # Aggregate load QPS / p99 for both GC trace and CPU profile runs
    agg_main_load = agg_load([p["load"] for p in passes if p.get("load")])
    agg_cpu_load = agg_load(
        [p["cpu_profile"]["load"] for p in passes if (p.get("cpu_profile") or {}).get("load")]
    )

    # Aggregate dotnet-counters mean values across passes
    counter_keys: set[str] = set()
    for p in passes:
        counter_keys.update((p.get("dotnet_counters", {}).get("counters") or {}).keys())
    agg_counters: dict[str, Any] = {}
    for ck in sorted(counter_keys):
        entries = [
            p["dotnet_counters"]["counters"][ck]
            for p in passes
            if ck in (p.get("dotnet_counters", {}).get("counters") or {})
        ]
        m_val, s_val = _mean_std([float(e.get("mean", 0)) for e in entries])
        max_val, _ = _mean_std([float(e.get("max", 0)) for e in entries])
        agg_counters[ck] = {
            "display_name": entries[0].get("display_name", ck),
            "unit": entries[0].get("unit", ""),
            "samples": sum(int(e.get("samples", 0)) for e in entries),
            "mean": m_val,
            "mean_std": s_val,
            "max": max_val,
            "last": entries[-1].get("last", m_val),
        }

    # Aggregate CPU topN (Exclusive & Inclusive) by function name across passes
    def agg_topn(key: str, sort_field: str) -> list[dict[str, Any]]:
        by_fn: dict[str, list[dict[str, Any]]] = {}
        for p in passes:
            for item in (p.get("cpu_profile", {}).get(key) or []):
                by_fn.setdefault(item["function"], []).append(item)
        rows: list[dict[str, Any]] = []
        n_passes = len(passes)
        for fn, items in by_fn.items():
            # Average over all passes (0 if absent in a pass)
            exc_vals = [float(x["exclusive_pct"]) for x in items] + [0.0] * max(0, n_passes - len(items))
            inc_vals = [float(x["inclusive_pct"]) for x in items] + [0.0] * max(0, n_passes - len(items))
            exc_m, exc_s = _mean_std(exc_vals)
            inc_m, inc_s = _mean_std(inc_vals)
            rows.append(
                {
                    "function": fn,
                    "exclusive_pct": round(exc_m, 2),
                    "exclusive_pct_std": round(exc_s, 2),
                    "inclusive_pct": round(inc_m, 2),
                    "inclusive_pct_std": round(inc_s, 2),
                    "exclusive_samples": sum(int(x["exclusive_samples"]) for x in items),
                    "inclusive_samples": sum(int(x["inclusive_samples"]) for x in items),
                    "seen_in_passes": len(items),
                }
            )
        rows.sort(key=lambda r: r[sort_field], reverse=True)
        for idx, r in enumerate(rows[:50], start=1):
            r["rank"] = idx
        return rows[:50]

    # Aggregate consumption_report across passes
    by_type: dict[str, list[dict[str, Any]]] = {}
    for p in passes:
        for item in (p.get("consumption_report") or []):
            by_type.setdefault(item["type"], []).append(item)
    agg_consumption: list[dict[str, Any]] = []
    for tname, items in by_type.items():
        cnt_m, _ = _mean_std([float(x["count"]) for x in items])
        mb_m, mb_s = _mean_std([float(x["mb"]) for x in items])
        pct_m, _ = _mean_std([float(x["pct_of_live_heap"]) for x in items])
        roots: list[str] = []
        for x in items:
            for r in (x.get("gc_roots") or []):
                if r not in roots:
                    roots.append(r)
        where_used = "; ".join(roots[:2]) if roots else str(items[-1].get("where_used") or "—")
        agg_consumption.append(
            {
                "type": tname,
                "count": round(cnt_m),
                "bytes": int(round(mb_m * 1024.0 * 1024.0)),
                "mb": round(mb_m, 3),
                "mb_std": round(mb_s, 3),
                "pct_of_live_heap": round(pct_m, 2),
                "gc_roots": roots[:4],
                "where_used": where_used,
            }
        )
    agg_consumption.sort(key=lambda r: r["mb"], reverse=True)

    # Aggregate dumpheap & gcdump totals
    gcdump_mb_m, _ = _mean_std([float(p.get("dotnet_gcdump", {}).get("total_mb", 0)) for p in passes])
    gcdump_obj_m, _ = _mean_std([float(p.get("dotnet_gcdump", {}).get("total_objects", 0)) for p in passes])
    dump_fields = {}
    for fld in ("gc_heap_mb", "gen0_mb", "gen1_mb", "gen2_mb", "loh_mb", "poh_mb", "thread_count"):
        m_v, _ = _mean_std([float(p.get("dotnet_dump", {}).get(fld, 0)) for p in passes])
        dump_fields[fld] = round(m_v, 3) if fld != "thread_count" else round(m_v)

    return {
        "timestamp_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "preset": preset,
        "repeats": len(passes),
        "trace_duration_s": trace_secs,
        "load": agg_main_load or last.get("load", {}),
        "dotnet_counters": {
            **last.get("dotnet_counters", {}),
            "counters": agg_counters,
        },
        "dotnet_trace": last.get("dotnet_trace", {}),
        "dotnet_stack": last.get("dotnet_stack", {}),
        "cpu_profile": {
            **last.get("cpu_profile", {}),
            "load": agg_cpu_load or last.get("cpu_profile", {}).get("load", {}),
            "top_exclusive": agg_topn("top_exclusive", "exclusive_pct"),
            "top_inclusive": agg_topn("top_inclusive", "inclusive_pct"),
        },
        "dotnet_gcdump": {
            **last.get("dotnet_gcdump", {}),
            "total_bytes": int(round(gcdump_mb_m * 1024.0 * 1024.0)),
            "total_mb": round(gcdump_mb_m, 3),
            "total_objects": round(gcdump_obj_m),
        },
        "dotnet_dump": {
            **last.get("dotnet_dump", {}),
            "gc_heap_bytes": int(round(dump_fields["gc_heap_mb"] * 1024.0 * 1024.0)),
            **dump_fields,
        },
        "consumption_report": agg_consumption[:60],
        "passes_count": len(passes),
    }


def run_one_diagnostic_pass(
    pass_idx: int,
    total_passes: int,
    args: argparse.Namespace,
    work_dir: Path,
    datasets_dir: Path,
    out_dir: Path,
    gc_dir: Path,
    trace_secs: int,
    concurrency: int,
    trace_bin: str,
    counters_bin: str,
    gcdump_bin: str,
    dump_bin: str,
    stack_bin: str | None,
    mendako_target: Path | str,
    sample_blocked: str | None,
    hot_file: Path,
) -> dict[str, Any]:
    pass_tag = uuid.uuid4().hex[:8]
    dmp_path = Path(f"/tmp/mendako_heap_{pass_tag}.dmp")
    use_sudo = False

    inst = None
    try:
        print(
            f"\n=== [Diagnostics pass {pass_idx + 1}/{total_passes}] Starting isolated Mendako instance ===",
            flush=True,
        )
        # Share host PID namespace, run as root with --privileged (bypassing setcap dumpable=0 lock) & mount /tmp so createdump and all dotnet-* tools work cleanly.
        inst = start_mendako(
            work_dir=work_dir,
            server_cpus=args.server_cpus,
            upstream_host="127.0.0.1",
            upstream_port=20053,
            mendako_target=mendako_target,
            sample_blocked=sample_blocked,
            extra_env={"DOTNET_EnableDiagnostics": "1"},
            extra_docker_args=[
                "--pid=host",
                "--privileged",
                "--user", "0:0",
                "--entrypoint", "dotnet",
                "-v", "/tmp:/tmp",
            ],
            extra_cmd_args=["Mendako.dll"],
        )
        host_pid = resolve_mendako_host_pid(inst)
        diag_sock = wait_for_pid_socket(host_pid, container_id=inst.container_id, timeout_s=30.0)
        use_sudo = not os.access(diag_sock, os.R_OK | os.W_OK) and can_use_sudo()
        print(f"  -> Attached to Mendako host PID {host_pid} (socket={diag_sock.name}, sudo={use_sudo})", flush=True)
        ep = inst.endpoint
        udp_target = ["--server", f"{ep.host}:{ep.udp_port}"]

        print("  -> Warming up JIT and L1 cache (4s)...", flush=True)
        subprocess.run(
            [
                "taskset", "-c", args.load_cpus,
                args.dnspyre_bin, *udp_target,
                "--concurrency", "16", "--duration", "4s",
                "--json", f"@{hot_file}",
            ],
            capture_output=True, text=True, timeout=60,
        )

        # 1a. dotnet-counters + dotnet-trace (gc-collect)
        counters_base = gc_dir / "dotnet_counters"
        counters_json = gc_dir / "dotnet_counters.json"
        counters_json.unlink(missing_ok=True)
        nettrace_path = gc_dir / "mendako_gc.nettrace"
        hh, rem = divmod(trace_secs, 3600)
        mm, ss = divmod(rem, 60)
        dur_str = f"00:{hh:02d}:{mm:02d}:{ss:02d}"
        print(f"  -> [1/5] Monitoring runtime counters (dotnet-counters) & GC trace (--profile gc-collect, {trace_secs}s)...", flush=True)
        counters_cmd = build_diag_cmd(
            [
                counters_bin, "collect",
                "-p", str(host_pid),
                "--format", "json",
                "--refresh-interval", "1",
                "--counters", "System.Runtime",
                "--output", str(counters_base),
            ],
            use_sudo=use_sudo,
        )
        counters_proc = subprocess.Popen(
            counters_cmd,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
        )

        trace_cmd = build_diag_cmd(
            [
                trace_bin, "collect",
                "-p", str(host_pid),
                "--profile", "gc-collect",
                "--duration", dur_str,
                "--output", str(nettrace_path),
            ],
            use_sudo=use_sudo,
        )
        trace_proc = subprocess.Popen(trace_cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        time.sleep(0.6)

        load_proc = subprocess.run(
            [
                "taskset", "-c", args.load_cpus,
                args.dnspyre_bin, *udp_target,
                "--concurrency", str(concurrency),
                "--duration", f"{trace_secs + 1}s",
                "--json", f"@{hot_file}",
            ],
            capture_output=True, text=True, timeout=trace_secs + 60,
        )
        load_summary = parse_dnspyre_summary(load_proc.stdout)

        try:
            trace_stdout, _ = trace_proc.communicate(timeout=30)
        except subprocess.TimeoutExpired:
            send_sigint(trace_proc, use_sudo)
            trace_stdout, _ = trace_proc.communicate(timeout=30)

        counters_stdout = ""
        try:
            if counters_proc.stdin:
                try:
                    counters_proc.stdin.write("q\n")
                    counters_proc.stdin.flush()
                except Exception:
                    pass
            try:
                counters_stdout, _ = counters_proc.communicate(timeout=8)
            except subprocess.TimeoutExpired:
                send_sigint(counters_proc, use_sudo)
                counters_stdout, _ = counters_proc.communicate(timeout=15)
        except subprocess.TimeoutExpired:
            if use_sudo:
                subprocess.run(["sudo", "-n", "pkill", "-TERM", "-P", str(counters_proc.pid)], capture_output=True)
                subprocess.run(["sudo", "-n", "kill", "-TERM", str(counters_proc.pid)], capture_output=True)
            else:
                counters_proc.terminate()
            try:
                counters_stdout, _ = counters_proc.communicate(timeout=10)
            except Exception:
                counters_proc.kill()

        (gc_dir / "dotnet_trace.log").write_text(trace_stdout or "", encoding="utf-8")
        (gc_dir / "dotnet_counters.log").write_text(counters_stdout or "", encoding="utf-8")
        if use_sudo and nettrace_path.exists():
            subprocess.run(["sudo", "-n", "chmod", "0644", str(nettrace_path)], capture_output=True)
        if not counters_json.exists() and counters_base.exists():
            counters_json = counters_base
        if use_sudo and counters_json.exists():
            subprocess.run(["sudo", "-n", "chmod", "0644", str(counters_json)], capture_output=True)
        counters_parsed = parse_dotnet_counters_json(counters_json)

        # 1b. dotnet-trace (dotnet-sampled-thread-time) + dotnet-stack
        cpu_trace_path = gc_dir / "mendako_cpu.nettrace"
        print(f"  -> [2/5] Collecting CPU call-stack profile (dotnet-trace --profile dotnet-sampled-thread-time, {trace_secs}s)...", flush=True)
        cpu_trace_cmd = build_diag_cmd(
            [
                trace_bin, "collect",
                "-p", str(host_pid),
                "--profile", "dotnet-sampled-thread-time",
                "--duration", dur_str,
                "--output", str(cpu_trace_path),
            ],
            use_sudo=use_sudo,
        )
        cpu_trace_proc = subprocess.Popen(cpu_trace_cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        time.sleep(0.5)

        cpu_load_proc = subprocess.Popen(
            [
                "taskset", "-c", args.load_cpus,
                args.dnspyre_bin, *udp_target,
                "--concurrency", str(concurrency),
                "--duration", f"{trace_secs + 1}s",
                "--json", f"@{hot_file}",
            ],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
        )

        stack_report_path = gc_dir / "thread_stacks.txt"
        stack_captured = False
        if stack_bin:
            time.sleep(min(3.0, trace_secs / 2.0))
            print("  -> [3/5] Capturing live thread call stacks (dotnet-stack)...", flush=True)
            stack_res = subprocess.run(
                build_diag_cmd(
                    [stack_bin, "report", "-p", str(host_pid)],
                    use_sudo=use_sudo,
                ),
                capture_output=True, text=True, timeout=30,
            )
            stack_txt = stack_res.stdout + ("\n" + stack_res.stderr if stack_res.stderr else "")
            stack_report_path.write_text(stack_txt, encoding="utf-8")
            stack_captured = stack_res.returncode == 0

        cpu_load_stdout, _ = cpu_load_proc.communicate(timeout=trace_secs + 60)
        cpu_load_summary = parse_dnspyre_summary(cpu_load_stdout)

        try:
            cpu_trace_stdout, _ = cpu_trace_proc.communicate(timeout=30)
        except subprocess.TimeoutExpired:
            send_sigint(cpu_trace_proc, use_sudo)
            cpu_trace_stdout, _ = cpu_trace_proc.communicate(timeout=30)

        (gc_dir / "dotnet_trace_cpu.log").write_text(cpu_trace_stdout or "", encoding="utf-8")
        if use_sudo and cpu_trace_path.exists():
            subprocess.run(["sudo", "-n", "chmod", "0644", str(cpu_trace_path)], capture_output=True)

        cpu_top_exc: list[dict[str, Any]] = []
        cpu_top_inc: list[dict[str, Any]] = []
        speedscope_path = gc_dir / "mendako_cpu.speedscope.json"
        if cpu_trace_path.exists():
            exc_res = subprocess.run(
                [trace_bin, "report", str(cpu_trace_path), "topN", "-n", "50"],
                capture_output=True, text=True, timeout=120,
            )
            exc_txt = exc_res.stdout or exc_res.stderr
            (gc_dir / "cpu_top50_exclusive.txt").write_text(exc_txt, encoding="utf-8")
            cpu_top_exc = parse_trace_topn(exc_txt)

            inc_res = subprocess.run(
                [trace_bin, "report", str(cpu_trace_path), "topN", "-n", "50", "--inclusive"],
                capture_output=True, text=True, timeout=120,
            )
            inc_txt = inc_res.stdout or inc_res.stderr
            (gc_dir / "cpu_top50_inclusive.txt").write_text(inc_txt, encoding="utf-8")
            cpu_top_inc = parse_trace_topn(inc_txt)

            subprocess.run(
                [
                    trace_bin, "convert", str(cpu_trace_path),
                    "--format", "Speedscope",
                    "--output", str(gc_dir / "mendako_cpu"),
                ],
                capture_output=True, text=True, timeout=120,
            )

        # 4 & 5: Collect dotnet-gcdump and dotnet-dump UNDER ACTIVE DNS LOAD so transient allocations, buffers & gcroot chains are live
        gcdump_path = gc_dir / "mendako_heap.gcdump"
        heap_load_proc = subprocess.Popen(
            [
                "taskset", "-c", args.load_cpus,
                args.dnspyre_bin, *udp_target,
                "--concurrency", str(concurrency),
                "--duration", "60s",
                "--json", f"@{hot_file}",
            ],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
        )
        try:
            time.sleep(2.0)

            print("  -> [4/5] Collecting dotnet-gcdump under active load...", flush=True)
            gcdump_collect = subprocess.run(
                build_diag_cmd(
                    [
                        gcdump_bin, "collect",
                        "-p", str(host_pid),
                        "--output", str(gcdump_path),
                    ],
                    use_sudo=use_sudo,
                ),
                capture_output=True, text=True, timeout=120,
            )
            if use_sudo and gcdump_path.exists():
                subprocess.run(["sudo", "-n", "chmod", "0644", str(gcdump_path)], capture_output=True)

            print("  -> [5/5] Collecting dotnet-dump (--type Heap) under active load...", flush=True)
            dump_collect = subprocess.run(
                build_diag_cmd(
                    [
                        dump_bin, "collect",
                        "-p", str(host_pid),
                        "--type", "Heap",
                        "--output", str(dmp_path),
                    ],
                    use_sudo=use_sudo,
                ),
                capture_output=True, text=True, timeout=180,
            )
        finally:
            if heap_load_proc.poll() is None:
                heap_load_proc.terminate()
            try:
                heap_load_proc.communicate(timeout=10)
            except Exception:
                heap_load_proc.kill()

        gcdump_report_text = ""
        if gcdump_path.exists():
            rep_res = subprocess.run(
                [gcdump_bin, "report", str(gcdump_path)],
                capture_output=True, text=True, timeout=60,
            )
            gcdump_report_text = rep_res.stdout or rep_res.stderr
        else:
            gcdump_report_text = gcdump_collect.stdout + "\n" + gcdump_collect.stderr
        (gc_dir / "gcdump_report.txt").write_text(gcdump_report_text, encoding="utf-8")
        gcdump_parsed = parse_gcdump_report(gcdump_report_text)

        dump_analyze_text = ""
        dmp_size_mb = 0.0
        dump_parsed: dict[str, Any] = {}
        consumption_report: list[dict[str, Any]] = []
        if dmp_path.exists():
            if use_sudo:
                subprocess.run(["sudo", "-n", "chmod", "0644", str(dmp_path)], capture_output=True)
            dmp_size_mb = round(dmp_path.stat().st_size / (1024.0 * 1024.0), 2)
            an_res = subprocess.run(
                [
                    dump_bin, "analyze", str(dmp_path),
                    "-c", "eeheap -gc",
                    "-c", "dumpheap -stat",
                    "-c", "clrthreads",
                    "-c", "syncblk",
                    "-c", "exit",
                ],
                capture_output=True, text=True, timeout=120,
            )
            dump_analyze_text = an_res.stdout + ("\n" + an_res.stderr if an_res.stderr else "")
            dump_parsed = parse_dump_analyze(dump_analyze_text)

            consumption_report = resolve_object_usage_with_gcroot(
                dump_bin=dump_bin,
                dmp_path=dmp_path,
                live_types=gcdump_parsed.get("top_types", []),
                dumpheap_types=dump_parsed.get("dumpheap_top_types", []),
                total_live_bytes=int(dump_parsed.get("gc_heap_bytes") or gcdump_parsed.get("total_bytes") or 0),
                gc_dir=gc_dir,
            )

            if args.keep_dump and pass_idx == total_passes - 1:
                shutil.move(str(dmp_path), str(gc_dir / "mendako_heap.dmp"))
            else:
                if use_sudo:
                    subprocess.run(["sudo", "-n", "rm", "-f", str(dmp_path)], capture_output=True)
                else:
                    dmp_path.unlink(missing_ok=True)
        else:
            dump_analyze_text = dump_collect.stdout + "\n" + dump_collect.stderr
            print(f"  -> [warn] dotnet-dump failed to produce dump:\n{dump_analyze_text}", flush=True)
            dump_parsed = parse_dump_analyze(dump_analyze_text)

        if not consumption_report:
            total_b = max(1, int(gcdump_parsed.get("total_bytes") or 0))
            for entry in gcdump_parsed.get("top_types", [])[:50]:
                consumption_report.append(
                    {
                        "type": entry["type"],
                        "count": int(entry["count"]),
                        "bytes": int(entry["bytes"]),
                        "mb": float(entry["mb"]),
                        "pct_of_live_heap": round((int(entry["bytes"]) / total_b) * 100.0, 2),
                        "dumpheap_count": int(entry["count"]),
                        "dumpheap_mb": float(entry["mb"]),
                        "gc_roots": [],
                        "where_used": "n/a (dump unavailable)",
                    }
                )

        (gc_dir / "dump_analyze.txt").write_text(dump_analyze_text, encoding="utf-8")

        nettrace_size_mb = round(nettrace_path.stat().st_size / (1024.0 * 1024.0), 2) if nettrace_path.exists() else 0.0
        cpu_trace_size_mb = round(cpu_trace_path.stat().st_size / (1024.0 * 1024.0), 2) if cpu_trace_path.exists() else 0.0
        gcdump_size_mb = round(gcdump_path.stat().st_size / (1024.0 * 1024.0), 2) if gcdump_path.exists() else 0.0

        return {
            "timestamp_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            "preset": args.preset,
            "trace_duration_s": trace_secs,
            "load": load_summary,
            "dotnet_counters": {
                "file": str(counters_json.relative_to(out_dir)) if counters_json.exists() else None,
                "exit_code": counters_proc.returncode,
                **counters_parsed,
            },
            "dotnet_trace": {
                "profile": "gc-collect",
                "file": str(nettrace_path.relative_to(out_dir)) if nettrace_path.exists() else None,
                "size_mb": nettrace_size_mb,
                "exit_code": trace_proc.returncode,
            },
            "dotnet_stack": {
                "file": str(stack_report_path.relative_to(out_dir)) if stack_report_path.exists() else None,
                "captured": stack_captured,
            },
            "cpu_profile": {
                "profile": "dotnet-sampled-thread-time",
                "file": str(cpu_trace_path.relative_to(out_dir)) if cpu_trace_path.exists() else None,
                "speedscope_file": str(speedscope_path.relative_to(out_dir)) if speedscope_path.exists() else None,
                "size_mb": cpu_trace_size_mb,
                "exit_code": cpu_trace_proc.returncode,
                "load": cpu_load_summary,
                "top_exclusive": cpu_top_exc,
                "top_inclusive": cpu_top_inc,
            },
            "dotnet_gcdump": {
                "file": str(gcdump_path.relative_to(out_dir)) if gcdump_path.exists() else None,
                "size_mb": gcdump_size_mb,
                "exit_code": gcdump_collect.returncode,
                **gcdump_parsed,
            },
            "dotnet_dump": {
                "dump_type": "Heap",
                "kept_dump": args.keep_dump,
                "dump_size_mb": dmp_size_mb,
                "exit_code": dump_collect.returncode,
                **dump_parsed,
            },
            "consumption_report": consumption_report,
        }
    finally:
        if inst is not None:
            inst.stop()
            cleanup_run_dir(inst)
        if dmp_path.exists():
            if use_sudo:
                subprocess.run(["sudo", "-n", "rm", "-f", str(dmp_path)], capture_output=True)
            else:
                dmp_path.unlink(missing_ok=True)


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Run standalone .NET GC & CPU analysis (dotnet-counters, dotnet-trace, dotnet-stack, dotnet-gcdump, dotnet-dump)"
    )
    parser.add_argument("--work-dir", type=Path, default=Path("benchmarks/work"))
    parser.add_argument("--out-dir", type=Path, default=Path("benchmarks/results"))
    parser.add_argument(
        "--preset",
        choices=["quick", "balanced", "thorough", "full"],
        default="balanced",
    )
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--upstream-delay-ms", type=int, default=0)
    parser.add_argument("--server-cpus", default="0-1")
    parser.add_argument("--load-cpus", default="2-3")
    parser.add_argument("--dnspyre-bin", default="dnspyre")
    parser.add_argument("--mock-upstream-bin", type=Path, default=Path("benchmarks/work/mock-upstream"))
    parser.add_argument("--mendako-image", default="mendako:bench")
    parser.add_argument("--mendako-dll", type=Path, default=None)
    parser.add_argument("--trace-secs", type=int, default=None)
    parser.add_argument("--keep-dump", action="store_true", default=False)
    args = parser.parse_args()

    work_dir = args.work_dir.resolve()
    datasets_dir = work_dir / "datasets"
    out_dir = args.out_dir.resolve()
    gc_dir = out_dir / "gc"
    gc_dir.mkdir(parents=True, exist_ok=True)

    prof = PRESET_GC_PARAMS[args.preset]
    trace_secs = max(5, args.trace_secs or int(prof["trace_secs"]))
    concurrency = int(prof["concurrency"])
    repeats = max(1, int(args.repeats))

    trace_bin = resolve_diag_tool("dotnet-trace")
    counters_bin = resolve_diag_tool("dotnet-counters")
    gcdump_bin = resolve_diag_tool("dotnet-gcdump")
    dump_bin = resolve_diag_tool("dotnet-dump")
    stack_bin = shutil.which("dotnet-stack") or (
        str(Path.home() / ".dotnet" / "tools" / "dotnet-stack")
        if (Path.home() / ".dotnet" / "tools" / "dotnet-stack").exists()
        else None
    )

    mendako_target: Path | str = args.mendako_dll.resolve() if args.mendako_dll else args.mendako_image
    meta_path = datasets_dir / "datasets_meta.json"
    sample_blocked = None
    if meta_path.exists():
        sample_blocked = json.loads(meta_path.read_text(encoding="utf-8")).get("sample_blocked_domain")

    hot_file = datasets_dir / "hot_zipf_queries.txt"
    if not hot_file.exists():
        raise FileNotFoundError(f"Hot queries dataset missing at {hot_file}")

    mock_log = (work_dir / "mock-upstream-gc.log").open("w", encoding="utf-8")
    mock_proc = subprocess.Popen(
        [
            "taskset",
            "-c",
            args.load_cpus,
            str(args.mock_upstream_bin.resolve()),
            "--dns-addr",
            "127.0.0.1:20053",
            "--http-addr",
            "127.0.0.1:20080",
            "--delay-ms",
            str(args.upstream_delay_ms),
            "--datasets-dir",
            str(datasets_dir),
        ],
        stdout=mock_log,
        stderr=subprocess.STDOUT,
        text=True,
    )

    try:
        wait_for_http("http://127.0.0.1:20080/health", timeout_s=20)
        passes: list[dict[str, Any]] = []
        for idx in range(repeats):
            pass_res = run_one_diagnostic_pass(
                pass_idx=idx,
                total_passes=repeats,
                args=args,
                work_dir=work_dir,
                datasets_dir=datasets_dir,
                out_dir=out_dir,
                gc_dir=gc_dir,
                trace_secs=trace_secs,
                concurrency=concurrency,
                trace_bin=trace_bin,
                counters_bin=counters_bin,
                gcdump_bin=gcdump_bin,
                dump_bin=dump_bin,
                stack_bin=stack_bin,
                mendako_target=mendako_target,
                sample_blocked=sample_blocked,
                hot_file=hot_file,
            )
            passes.append(pass_res)

        summary = aggregate_gc_cpu_passes(passes, preset=args.preset, trace_secs=trace_secs)
        summary["host"] = collect_host_info(args.mendako_image if not args.mendako_dll else None)
        (out_dir / "gc_analysis.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        (gc_dir / "gc_analysis.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        write_consumption_markdown(summary, gc_dir / "consumption_report.md")
        print(
            f"[GC & CPU Analysis] Done ({repeats} passes): "
            f"cpu_top_exc={len(summary.get('cpu_profile', {}).get('top_exclusive', []))}, "
            f"gcdump={summary.get('dotnet_gcdump', {}).get('total_mb', 0)}MB live ({summary.get('dotnet_gcdump', {}).get('total_objects', 0)} objs), "
            f"dump eeheap={summary.get('dotnet_dump', {}).get('gc_heap_mb', 0)}MB, "
            f"consumption_rows={len(summary.get('consumption_report', []))}",
            flush=True,
        )
    finally:
        mock_proc.terminate()
        try:
            mock_proc.wait(timeout=5)
        except Exception:
            mock_proc.kill()
        mock_log.close()


if __name__ == "__main__":
    main()
