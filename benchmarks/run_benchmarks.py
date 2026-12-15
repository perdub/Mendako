#!/usr/bin/env python3
"""Anti-combinatorial DNS benchmark runner using dnspyre across cold/hot/ramp/transports."""

from __future__ import annotations

import argparse
import json
import os
import statistics
import subprocess
import time
import urllib.request
from pathlib import Path
from typing import Any

from servers import (
    SERVER_STARTERS,
    ResourceSampler,
    ServerEndpoint,
    ServerInstance,
    cleanup_run_dir,
    wait_for_http,
)


def parse_dnspyre_json(raw_stdout: str) -> dict[str, Any]:
    # dnspyre may print leading status lines before JSON object
    start = raw_stdout.find("{")
    if start < 0:
        raise RuntimeError(f"dnspyre did not emit JSON: {raw_stdout[:400]}")
    data = json.loads(raw_stdout[start:])

    lat = data.get("latencyStats") or {}

    def pick_ms(*keys: str) -> float:
        for k in keys:
            if k in lat and lat[k] is not None:
                return float(lat[k])
        return 0.0

    total = int(data.get("totalRequests", 0))
    errors = int(data.get("totalErrors", 0))
    qps = float(data.get("queriesPerSecond", 0.0))
    duration_s = float(data.get("benchmarkDurationSeconds", 0.0))

    return {
        "total_requests": total,
        "total_errors": errors,
        "error_rate_pct": (errors / total * 100.0) if total > 0 else 0.0,
        "qps": qps,
        "duration_s": duration_s,
        "p50_ms": pick_ms("p50Ms", "p50", "meanMs", "mean"),
        "p90_ms": pick_ms("p90Ms", "p90"),
        "p95_ms": pick_ms("p95Ms", "p95"),
        "p99_ms": pick_ms("p99Ms", "p99"),
        "max_ms": pick_ms("maxMs", "max"),
        "rcodes": data.get("responseRcodes") or {},
    }


def get_upstream_counter() -> int:
    try:
        with urllib.request.urlopen("http://127.0.0.1:20080/stats", timeout=2) as resp:
            return int(json.loads(resp.read().decode("utf-8")).get("upstream_queries", 0))
    except Exception:
        return 0


def reset_upstream_counter() -> None:
    try:
        urllib.request.urlopen("http://127.0.0.1:20080/stats/reset", timeout=2).read()
    except Exception:
        pass


def run_dnspyre(
    dnspyre_bin: str,
    load_cpus: str,
    target_args: list[str],
    queries_file: Path,
    concurrency: int = 32,
    duration: str | None = "20s",
    number: int | None = None,
    rate_limit: int | None = None,
    instance: ServerInstance | None = None,
) -> dict[str, Any]:
    cmd = [
        "taskset",
        "-c",
        load_cpus,
        dnspyre_bin,
        *target_args,
        "--concurrency",
        str(concurrency),
        "--json",
    ]
    if duration is not None:
        cmd.extend(["--duration", duration])
    if number is not None:
        cmd.extend(["--number", str(number)])
    if rate_limit is not None:
        cmd.extend(["--rate-limit", str(rate_limit)])
    cmd.append(f"@{queries_file}")

    reset_upstream_counter()
    sampler = ResourceSampler(instance) if instance else None
    if sampler:
        sampler.start()

    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=300)
    finally:
        avg_cpu, peak_rss = sampler.stop() if sampler else (0.0, 0.0)

    if proc.returncode != 0 and "{" not in proc.stdout:
        raise RuntimeError(f"dnspyre failed ({proc.returncode}): {proc.stderr[:400]}")

    metrics = parse_dnspyre_json(proc.stdout)
    metrics["avg_cpu_pct"] = round(avg_cpu, 2)
    metrics["peak_rss_mb"] = round(peak_rss, 2)
    metrics["upstream_misses"] = get_upstream_counter()
    return metrics


def transport_target_args(ep: ServerEndpoint, proto: str) -> list[str] | None:
    if proto == "udp":
        return ["--server", f"{ep.host}:{ep.udp_port}"]
    if proto == "tcp":
        return ["--tcp", "--server", f"{ep.host}:{ep.tcp_port}"]
    if proto == "dot":
        if ep.dot_port is None:
            return None
        return ["--dot", "--insecure", "--server", f"{ep.host}:{ep.dot_port}"]
    if proto == "doh":
        if ep.doh_url is None:
            return None
        return ["--server", ep.doh_url, "--doh-protocol", "2", "--insecure"]
    if proto == "doq":
        if ep.doq_port is None:
            return None
        return ["--server", f"quic://{ep.host}:{ep.doq_port}", "--insecure"]
    return None


def aggregate_metrics(samples: list[dict[str, Any]]) -> dict[str, Any]:
    if not samples:
        return {}
    numeric_keys = [
        "qps",
        "p50_ms",
        "p90_ms",
        "p95_ms",
        "p99_ms",
        "max_ms",
        "error_rate_pct",
        "avg_cpu_pct",
        "peak_rss_mb",
        "upstream_misses",
    ]
    out: dict[str, Any] = {"repeats": len(samples), "raw": samples}
    for k in numeric_keys:
        vals = [float(s.get(k, 0.0)) for s in samples]
        mean = statistics.mean(vals)
        std = statistics.stdev(vals) if len(vals) > 1 else 0.0
        out[k] = round(mean, 3)
        out[f"{k}_std"] = round(std, 3)
        out[f"{k}_min"] = round(min(vals), 3)
        out[f"{k}_max"] = round(max(vals), 3)
    return out


def start_single_server(
    server_name: str,
    work_dir: Path,
    server_cpus: str,
    mendako_dll: Path | None,
) -> ServerInstance:
    starter = SERVER_STARTERS[server_name]
    if server_name == "mendako":
        if mendako_dll is None or not mendako_dll.exists():
            raise FileNotFoundError(f"Mendako.dll not found at {mendako_dll}")
        return starter(work_dir, server_cpus, "127.0.0.1", 20053, mendako_dll)
    return starter(work_dir, server_cpus, "127.0.0.1", 20053)


def run_one_pass_for_server(
    server_name: str,
    repeat_idx: int,
    work_dir: Path,
    datasets_dir: Path,
    dnspyre_bin: str,
    server_cpus: str,
    load_cpus: str,
    mendako_dll: Path | None,
    mode: str,
    transports: list[str],
) -> dict[str, Any]:
    print(f"\n=== [{server_name}] pass #{repeat_idx + 1} (cold + hot + ramp + transports) ===")
    inst = start_single_server(server_name, work_dir, server_cpus, mendako_dll)
    ep = inst.endpoint
    result: dict[str, Any] = {
        "display_name": ep.display_name,
        "startup_ms": round(inst.startup_ms, 2),
        "idle_rss_mb": round(inst.idle_rss_mb, 2),
        "cold": {},
        "hot": {},
        "ramp": [],
        "transports": {},
    }

    try:
        cold_file = datasets_dir / "cold_queries.txt"
        hot_file = datasets_dir / "hot_zipf_queries.txt"
        udp_args = transport_target_args(ep, "udp")
        assert udp_args is not None

        # Profile A1: Cold path (fresh server, uncached unique domains)
        cold_budget = 40_000 if mode == "full" else 8_000
        print(f"  -> Profile A1: Cold UDP ({cold_budget} unique queries)")
        result["cold"] = run_dnspyre(
            dnspyre_bin,
            load_cpus,
            udp_args,
            cold_file,
            concurrency=24,
            duration=None,
            number=cold_budget,
            instance=inst,
        )

        # Profile A2: Hot path warmup + saturated UDP QPS
        hot_dur = "20s" if mode == "full" else "8s"
        run_dnspyre(dnspyre_bin, load_cpus, udp_args, hot_file, concurrency=16, duration="4s")
        print(f"  -> Profile A2: Hot UDP ({hot_dur})")
        result["hot"] = run_dnspyre(
            dnspyre_bin,
            load_cpus,
            udp_args,
            hot_file,
            concurrency=32,
            duration=hot_dur,
            instance=inst,
        )

        # Profile B: RPS Ramp-up (saturation curve)
        ramp_steps = (
            [1000, 2500, 5000, 10000, 20000, 40000]
            if mode == "full"
            else [1000, 5000, 15000]
        )
        ramp_dur = "12s" if mode == "full" else "6s"
        for target_rps in ramp_steps:
            print(f"  -> Profile B: Ramp-up target={target_rps} RPS ({ramp_dur})")
            step_res = run_dnspyre(
                dnspyre_bin,
                load_cpus,
                udp_args,
                hot_file,
                concurrency=32,
                duration=ramp_dur,
                rate_limit=target_rps,
                instance=inst,
            )
            step_res["target_rps"] = target_rps
            result["ramp"].append(step_res)
            if step_res["error_rate_pct"] > 10.0 or step_res["p99_ms"] > 500.0:
                print(
                    f"     [stop ramp] saturation reached (err={step_res['error_rate_pct']:.1f}%, p99={step_res['p99_ms']:.1f}ms)"
                )
                break

        # Profile C: Transport comparison
        tr_dur = "15s" if mode == "full" else "6s"
        for proto in transports:
            t_args = transport_target_args(ep, proto)
            if t_args is None:
                continue
            print(f"  -> Profile C: Transport {proto.upper()} ({tr_dur})")
            try:
                result["transports"][proto] = run_dnspyre(
                    dnspyre_bin,
                    load_cpus,
                    t_args,
                    hot_file,
                    concurrency=16,
                    duration=tr_dur,
                    instance=inst,
                )
            except Exception as exc:
                print(f"     [warn] transport {proto} failed for {server_name}: {exc}")
                result["transports"][proto] = {"error": str(exc)}
    finally:
        inst.stop()
        cleanup_run_dir(inst)

    return result


def aggregate_server_passes(passes: list[dict[str, Any]]) -> dict[str, Any]:
    if not passes:
        return {}
    display_name = passes[0]["display_name"]
    startup_vals = [p["startup_ms"] for p in passes]
    idle_vals = [p["idle_rss_mb"] for p in passes]

    ramp_by_target: dict[int, list[dict[str, Any]]] = {}
    for p in passes:
        for step in p["ramp"]:
            ramp_by_target.setdefault(step["target_rps"], []).append(step)

    agg_ramp = []
    for target_rps in sorted(ramp_by_target):
        entry = aggregate_metrics(ramp_by_target[target_rps])
        entry["target_rps"] = target_rps
        agg_ramp.append(entry)

    all_protos: set[str] = set()
    for p in passes:
        all_protos.update(p["transports"].keys())

    agg_transports: dict[str, Any] = {}
    for proto in sorted(all_protos):
        valid = [p["transports"][proto] for p in passes if proto in p["transports"] and "qps" in p["transports"][proto]]
        if valid:
            agg_transports[proto] = aggregate_metrics(valid)

    return {
        "display_name": display_name,
        "repeats": len(passes),
        "startup_ms": round(statistics.mean(startup_vals), 2),
        "startup_ms_std": round(statistics.stdev(startup_vals), 2) if len(startup_vals) > 1 else 0.0,
        "idle_rss_mb": round(statistics.mean(idle_vals), 2),
        "idle_rss_mb_std": round(statistics.stdev(idle_vals), 2) if len(idle_vals) > 1 else 0.0,
        "cold": aggregate_metrics([p["cold"] for p in passes if p.get("cold")]),
        "hot": aggregate_metrics([p["hot"] for p in passes if p.get("hot")]),
        "ramp": agg_ramp,
        "transports": agg_transports,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description="Run DNS benchmark suite")
    parser.add_argument("--work-dir", type=Path, default=Path("benchmarks/work"))
    parser.add_argument("--out-dir", type=Path, default=Path("benchmarks/results"))
    parser.add_argument("--mode", choices=["quick", "full"], default="full")
    parser.add_argument(
        "--servers",
        default="mendako,adguard,technitium,pihole,coredns,unbound",
    )
    parser.add_argument("--transports", default="udp,tcp,dot,doh,doq")
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--cooldown-secs", type=int, default=150)
    parser.add_argument("--server-cpus", default="0-1")
    parser.add_argument("--load-cpus", default="2-3")
    parser.add_argument("--upstream-delay-ms", type=int, default=0)
    parser.add_argument("--dnspyre-bin", default="dnspyre")
    parser.add_argument("--mock-upstream-bin", type=Path, default=Path("benchmarks/work/mock-upstream"))
    parser.add_argument("--mendako-dll", type=Path, default=Path("benchmarks/work/mendako/Mendako.dll"))
    args = parser.parse_args()

    work_dir = args.work_dir.resolve()
    datasets_dir = work_dir / "datasets"
    out_dir = args.out_dir.resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    servers = [s.strip().lower() for s in args.servers.split(",") if s.strip() in SERVER_STARTERS]
    transports = [t.strip().lower() for t in args.transports.split(",") if t.strip()]

    # Launch mock upstream pinned on load CPUs
    mock_log = (work_dir / "mock-upstream.log").open("w", encoding="utf-8")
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

    passes_by_server: dict[str, list[dict[str, Any]]] = {s: [] for s in servers}

    try:
        wait_for_http("http://127.0.0.1:20080/health", timeout_s=20)
        for rep in range(args.repeats):
            if rep > 0 and args.cooldown_secs > 0:
                print(f"\n[cooldown] waiting {args.cooldown_secs}s before repeat #{rep + 1}...")
                time.sleep(args.cooldown_secs)
            for server_name in servers:
                try:
                    pass_res = run_one_pass_for_server(
                        server_name=server_name,
                        repeat_idx=rep,
                        work_dir=work_dir,
                        datasets_dir=datasets_dir,
                        dnspyre_bin=args.dnspyre_bin,
                        server_cpus=args.server_cpus,
                        load_cpus=args.load_cpus,
                        mendako_dll=args.mendako_dll.resolve() if args.mendako_dll else None,
                        mode=args.mode,
                        transports=transports,
                    )
                    passes_by_server[server_name].append(pass_res)
                except Exception as exc:
                    print(f"[error] {server_name} pass #{rep + 1} failed: {exc}")

        summary = {
            "meta": {
                "mode": args.mode,
                "repeats": args.repeats,
                "cooldown_secs": args.cooldown_secs,
                "server_cpus": args.server_cpus,
                "load_cpus": args.load_cpus,
                "upstream_delay_ms": args.upstream_delay_ms,
                "timestamp_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            },
            "servers": {
                s: aggregate_server_passes(passes)
                for s, passes in passes_by_server.items()
                if passes
            },
        }
        (out_dir / "summary.json").write_text(
            json.dumps(summary, indent=2), encoding="utf-8"
        )
        print(f"\nSaved benchmark summary to {out_dir / 'summary.json'}")
    finally:
        mock_proc.terminate()
        try:
            mock_proc.wait(timeout=5)
        except Exception:
            mock_proc.kill()
        mock_log.close()


if __name__ == "__main__":
    main()
