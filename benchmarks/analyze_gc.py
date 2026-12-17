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
import urllib.request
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
        if type_name in ("Type", "===="):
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
        "top_types": items[:20],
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

    # Parse segments from `eeheap -gc` (per-heap sections: generation 0/1/2, LOH, POH)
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
    ephemeral_allocated = 0

    for line in lines:
        low = line.strip().lower()
        if low.startswith("heap "):
            in_loh = False
            in_poh = False
            gen_starts = {}
            ephemeral_allocated = 0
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
                # Ephemeral segment holding gen2 / gen1 / gen0
                ephemeral_allocated = allocated
                g2_start = gen_starts.get(2, begin)
                g1_start = gen_starts.get(1, g2_start)
                g0_start = gen_starts.get(0, g1_start)
                gen2_bytes += max(0, g1_start - g2_start)
                gen1_bytes += max(0, g0_start - g1_start)
                gen0_bytes += max(0, ephemeral_allocated - g0_start)
            elif not in_loh and not in_poh and gen_starts:
                # Non-ephemeral gen2 segment
                gen2_bytes += size

    # Parse `dumpheap -stat` rows: <MT> <Count> <TotalSize> <Class Name>
    dumpheap_types: list[dict[str, Any]] = []
    dh_re = re.compile(r"^\s*[0-9a-fA-F]{8,16}\s+(\d+)\s+(\d+)\s+(.+?)\s*$")
    for line in lines:
        md = dh_re.match(line)
        if md:
            cnt = int(md.group(1))
            sz = int(md.group(2))
            name = md.group(3).strip()
            dumpheap_types.append(
                {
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
        "dumpheap_top_types": dumpheap_types[:20],
    }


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

        # Warmup before profiling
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

        # 3. dotnet-dump collect + analyze (eeheap -gc, dumpheap -stat, clrthreads)
        dmp_path = diag_dir / "mendako_heap.dmp"
        print("  -> [3/3] Collecting dotnet-dump (--type Heap) and running SOS analysis...", flush=True)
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
            if args.keep_dump:
                shutil.move(str(dmp_path), str(gc_dir / "mendako_heap.dmp"))
            else:
                dmp_path.unlink(missing_ok=True)
        else:
            dump_analyze_text = dump_collect.stdout + "\n" + dump_collect.stderr

        (gc_dir / "dump_analyze.txt").write_text(dump_analyze_text, encoding="utf-8")
        dump_parsed = parse_dump_analyze(dump_analyze_text)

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
        }
        (out_dir / "gc_analysis.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        (gc_dir / "gc_analysis.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        print(
            f"[GC Analysis] Done: nettrace={nettrace_size_mb}MB, "
            f"gcdump={gcdump_parsed.get('total_mb', 0)}MB live ({gcdump_parsed.get('total_objects', 0)} objs), "
            f"dump eeheap={dump_parsed.get('gc_heap_mb', 0)}MB",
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
