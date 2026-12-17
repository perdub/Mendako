#!/usr/bin/env python3
"""Standalone .NET GC analysis step for Mendako using dotnet-trace, dotnet-gcdump, and dotnet-dump."""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import signal
import subprocess
import time
import uuid
from pathlib import Path
from typing import Any

from servers import cleanup_run_dir, start_mendako, wait_for_http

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


def wait_for_socket(sock_path: Path, timeout_s: float = 30.0) -> None:
    deadline = time.perf_counter() + timeout_s
    while time.perf_counter() < deadline:
        if sock_path.exists():
            return
        time.sleep(0.1)
    raise TimeoutError(f"Diagnostic port socket did not appear at {sock_path} within {timeout_s}s.")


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
    elapsed_ns = int(data.get("elapsed", 0) or 0)
    dur_s = max(0.01, elapsed_ns / 1_000_000_000.0) if elapsed_ns > 0 else 1.0
    lat = data.get("latency", {}) or {}
    return {
        "total_requests": total,
        "total_errors": errors,
        "duration_s": round(dur_s, 2),
        "qps": round(total / dur_s, 2),
        "p99_ms": round(float(lat.get("p99", 0) or 0) / 1_000_000.0, 3),
    }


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
    m_total = re.search(r"GC Heap Size:\s*Size:\s*0x[0-9a-fA-F]+\s*\((\d+)\)\s*bytes", text)
    if m_total:
        gc_heap_bytes = int(m_total.group(1))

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
    gen_start_re = re.compile(
        r"^\s*generation\s+([012])\s+starts at\s+(?:0x)?([0-9a-fA-F]+)", re.IGNORECASE
    )

    lines = text.splitlines()
    in_loh = False
    in_poh = False
    gen_starts: dict[int, int] = {}

    for line in lines:
        low = line.strip().lower()
        if low.startswith("heap "):
            in_loh = False
            in_poh = False
            gen_starts = {}
            continue
        mg = gen_start_re.match(line)
        if mg:
            gen_starts[int(mg.group(1))] = int(mg.group(2), 16)
            continue
        if "large object heap" in low:
            in_loh = True
            in_poh = False
            continue
        if "pinned object heap" in low:
            in_poh = True
            in_loh = False
            continue
        if "gc heap size:" in low:
            in_loh = False
            in_poh = False
            continue

        ms = seg_re.match(line)
        if ms:
            begin = int(ms.group(1), 16)
            allocated = int(ms.group(2), 16)
            size = max(0, allocated - begin)
            if in_loh:
                loh_bytes += size
            elif in_poh:
                poh_bytes += size
            elif gen_starts and begin <= gen_starts.get(0, 0) <= allocated:
                g2_start = gen_starts.get(2, begin)
                g1_start = gen_starts.get(1, g2_start)
                g0_start = gen_starts.get(0, g1_start)
                gen2_bytes += max(0, g1_start - g2_start)
                gen1_bytes += max(0, g0_start - g1_start)
                gen0_bytes += max(0, allocated - g0_start)
            elif not in_loh and not in_poh and gen_starts:
                gen2_bytes += size

    dumpheap_types: list[dict[str, Any]] = []
    dh_re = re.compile(r"^\s*([0-9a-fA-F]{8,16})\s+(\d+)\s+(\d+)\s+(.+?)\s*$")
    for line in lines:
        md = dh_re.match(line)
        if md:
            mt = md.group(1).strip()
            cnt = int(md.group(2))
            sz = int(md.group(3))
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

    # Select top 50 by live size, plus any Mendako.*/ARSoft.* types in top 100 if not already included
    base_list = live_types if live_types else dumpheap_types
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

    obj_row_re = re.compile(r"^\s*(?:0x)?([0-9a-fA-F]{8,16})\s+(?:0x)?[0-9a-fA-F]{8,16}\s+(\d+)\s*$")
    sampled_addrs: list[tuple[str, list[str]]] = []

    for idx, entry in enumerate(selected):
        tname = entry["type"]
        sec = sections[idx] if idx < len(sections) else ""
        objs: list[tuple[str, int]] = []
        for line in sec.splitlines():
            m = obj_row_re.match(line)
            if m:
                objs.append((m.group(1), int(m.group(2))))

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
    out_path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Run standalone .NET GC analysis (dotnet-trace, dotnet-gcdump, dotnet-dump)"
    )
    parser.add_argument("--work-dir", type=Path, default=Path("benchmarks/work"))
    parser.add_argument("--out-dir", type=Path, default=Path("benchmarks/results"))
    parser.add_argument(
        "--preset",
        choices=["quick", "balanced", "thorough", "full"],
        default="balanced",
    )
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

    trace_bin = resolve_diag_tool("dotnet-trace")
    gcdump_bin = resolve_diag_tool("dotnet-gcdump")
    dump_bin = resolve_diag_tool("dotnet-dump")

    mendako_target: Path | str = args.mendako_dll.resolve() if args.mendako_dll else args.mendako_image
    meta_path = datasets_dir / "datasets_meta.json"
    sample_blocked = None
    if meta_path.exists():
        sample_blocked = json.loads(meta_path.read_text(encoding="utf-8")).get("sample_blocked_domain")

    hot_file = datasets_dir / "hot_zipf_queries.txt"
    if not hot_file.exists():
        raise FileNotFoundError(f"Hot queries dataset missing at {hot_file}")

    diag_dir = (work_dir / f"gc_diag_{uuid.uuid4().hex[:8]}").resolve()
    diag_dir.mkdir(parents=True, exist_ok=True)
    os.chmod(diag_dir, 0o777)
    diag_sock = diag_dir / "mendako.sock"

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

    inst = None
    try:
        wait_for_http("http://127.0.0.1:20080/health", timeout_s=20)
        print("\n=== [GC Analysis] Starting isolated Mendako instance with diagnostic port ===", flush=True)
        inst = start_mendako(
            work_dir=work_dir,
            server_cpus=args.server_cpus,
            upstream_host="127.0.0.1",
            upstream_port=20053,
            mendako_target=mendako_target,
            sample_blocked=sample_blocked,
            extra_env={"DOTNET_DiagnosticPorts": f"{diag_sock},listen,nosuspend"},
            extra_docker_args=["-v", f"{diag_dir}:{diag_dir}"],
        )
        wait_for_socket(diag_sock, timeout_s=30.0)

        use_sudo = not os.access(diag_sock, os.R_OK | os.W_OK) and can_use_sudo()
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

        # 1. dotnet-trace (gc-collect) under active hot UDP load
        nettrace_path = gc_dir / "mendako_gc.nettrace"
        hh, rem = divmod(trace_secs, 3600)
        mm, ss = divmod(rem, 60)
        dur_str = f"00:{hh:02d}:{mm:02d}:{ss:02d}"
        print(f"  -> [1/3] Collecting dotnet-trace (--profile gc-collect, {trace_secs}s) under load...", flush=True)
        trace_cmd = build_diag_cmd(
            [
                trace_bin, "collect",
                "--diagnostic-port", f"{diag_sock},connect",
                "--profile", "gc-collect",
                "--duration", dur_str,
                "--output", str(nettrace_path),
            ],
            use_sudo=use_sudo,
        )
        trace_proc = subprocess.Popen(trace_cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        time.sleep(0.5)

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
            trace_proc.send_signal(signal.SIGINT)
            trace_stdout, _ = trace_proc.communicate(timeout=30)

        (gc_dir / "dotnet_trace.log").write_text(trace_stdout or "", encoding="utf-8")
        if use_sudo and nettrace_path.exists():
            subprocess.run(["sudo", "-n", "chmod", "0644", str(nettrace_path)], capture_output=True)

        # 2. dotnet-gcdump collect + report
        gcdump_path = gc_dir / "mendako_heap.gcdump"
        print("  -> [2/3] Collecting dotnet-gcdump and generating heap report...", flush=True)
        gcdump_collect = subprocess.run(
            build_diag_cmd(
                [
                    gcdump_bin, "collect",
                    "--diagnostic-port", f"{diag_sock},connect",
                    "--output", str(gcdump_path),
                ],
                use_sudo=use_sudo,
            ),
            capture_output=True, text=True, timeout=120,
        )
        if use_sudo and gcdump_path.exists():
            subprocess.run(["sudo", "-n", "chmod", "0644", str(gcdump_path)], capture_output=True)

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

        # 3. dotnet-dump collect + analyze (eeheap -gc, dumpheap -stat, clrthreads, gcroot)
        dmp_path = diag_dir / "mendako_heap.dmp"
        print("  -> [3/3] Collecting dotnet-dump (--type Heap), SOS stats & gcroot chains...", flush=True)
        dump_collect = subprocess.run(
            build_diag_cmd(
                [
                    dump_bin, "collect",
                    "--diagnostic-port", f"{diag_sock},connect",
                    "--type", "Heap",
                    "--output", str(dmp_path),
                ],
                use_sudo=use_sudo,
            ),
            capture_output=True, text=True, timeout=180,
        )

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
                total_live_bytes=int(gcdump_parsed.get("total_bytes") or dump_parsed.get("gc_heap_bytes") or 0),
                gc_dir=gc_dir,
            )

            if args.keep_dump:
                shutil.move(str(dmp_path), str(gc_dir / "mendako_heap.dmp"))
            else:
                dmp_path.unlink(missing_ok=True)
        else:
            dump_analyze_text = dump_collect.stdout + "\n" + dump_collect.stderr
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

        nettrace_size_mb = (
            round(nettrace_path.stat().st_size / (1024.0 * 1024.0), 2)
            if nettrace_path.exists()
            else 0.0
        )
        gcdump_size_mb = (
            round(gcdump_path.stat().st_size / (1024.0 * 1024.0), 2)
            if gcdump_path.exists()
            else 0.0
        )

        summary: dict[str, Any] = {
            "timestamp_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            "preset": args.preset,
            "trace_duration_s": trace_secs,
            "load": load_summary,
            "dotnet_trace": {
                "profile": "gc-collect",
                "file": str(nettrace_path.relative_to(out_dir)) if nettrace_path.exists() else None,
                "size_mb": nettrace_size_mb,
                "exit_code": trace_proc.returncode,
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
        (out_dir / "gc_analysis.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        (gc_dir / "gc_analysis.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        write_consumption_markdown(summary, gc_dir / "consumption_report.md")
        print(
            f"[GC Analysis] Done: nettrace={nettrace_size_mb}MB, "
            f"gcdump={gcdump_parsed.get('total_mb', 0)}MB live ({gcdump_parsed.get('total_objects', 0)} objs), "
            f"dump eeheap={dump_parsed.get('gc_heap_mb', 0)}MB, "
            f"consumption_rows={len(consumption_report)}",
            flush=True,
        )
    finally:
        if inst is not None:
            inst.stop()
            cleanup_run_dir(inst)
        shutil.rmtree(diag_dir, ignore_errors=True)
        mock_proc.terminate()
        try:
            mock_proc.wait(timeout=5)
        except Exception:
            mock_proc.kill()
        mock_log.close()


if __name__ == "__main__":
    main()
