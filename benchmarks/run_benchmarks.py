#!/usr/bin/env python3
"""Anti-combinatorial DNS benchmark runner using dnspyre across cold/hot/ramp/transports."""

from __future__ import annotations

import argparse
import json
import random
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
    collect_host_info,
    parse_cpu_list,
    wait_for_http,
)


def histogram_percentile(dist: list[dict[str, Any]], q: float) -> float | None:
    """Estimate quantile q in [0, 1] from dnspyre's latencyDistribution buckets."""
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
        return None
    buckets.sort(key=lambda x: x[0])
    target = total * q
    cum = 0
    prev_ms = 0.0
    for ms, cnt in buckets:
        if cum + cnt >= target:
            frac = (target - cum) / max(1, cnt)
            return prev_ms + frac * max(0.0, ms - prev_ms)
        cum += cnt
        prev_ms = ms
    return buckets[-1][0]


def parse_dnspyre_json(raw_stdout: str) -> dict[str, Any]:
    # dnspyre may print leading status lines before JSON object
    start = raw_stdout.find("{")
    if start < 0:
        raise RuntimeError(f"dnspyre did not emit JSON: {raw_stdout[:400]}")
    data = json.loads(raw_stdout[start:])

    lat = data.get("latencyStats") or {}
    dist = data.get("latencyDistribution") or []

    def pick_ms(*keys: str) -> float:
        for k in keys:
            if k in lat and lat[k] is not None:
                return float(lat[k])
        return 0.0

    total = int(data.get("totalRequests", 0))
    errors = int(data.get("totalErrors", 0))
    qps = float(data.get("queriesPerSecond", 0.0))
    duration_s = float(data.get("benchmarkDurationSeconds", 0.0))

    p50 = pick_ms("p50Ms", "p50", "meanMs", "mean")
    p75 = pick_ms("p75Ms", "p75")
    p90 = pick_ms("p90Ms", "p90")
    p95 = pick_ms("p95Ms", "p95")
    p99 = pick_ms("p99Ms", "p99")
    max_ms = pick_ms("maxMs", "max")

    p10 = histogram_percentile(dist, 0.10)
    p25 = histogram_percentile(dist, 0.25)
    p999 = histogram_percentile(dist, 0.999)
    if p75 <= 0:
        p75 = histogram_percentile(dist, 0.75) or p90
    if p999 is None:
        p999 = p99 + 0.5 * max(0.0, max_ms - p99)

    rcodes = data.get("responseRcodes") or {}
    valid_cnt = int(rcodes.get("NOERROR", 0)) + int(rcodes.get("NXDOMAIN", 0))
    valid_pct = (valid_cnt / total * 100.0) if total > 0 else 0.0

    return {
        "total_requests": total,
        "total_errors": errors,
        "error_rate_pct": (errors / total * 100.0) if total > 0 else 0.0,
        "valid_success_pct": round(valid_pct, 2),
        "qps": qps,
        "duration_s": duration_s,
        "min_ms": pick_ms("minMs", "min"),
        "mean_ms": pick_ms("meanMs", "mean"),
        "std_ms": pick_ms("stdMs", "std"),
        "p10_ms": round(p10 if p10 is not None else pick_ms("minMs", "min"), 3),
        "p25_ms": round(p25 if p25 is not None else p50 * 0.6, 3),
        "p50_ms": p50,
        "p75_ms": p75,
        "p90_ms": p90,
        "p95_ms": p95,
        "p99_ms": p99,
        "p999_ms": round(p999, 3),
        "max_ms": max_ms,
        "rcodes": rcodes,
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
    probability: float | None = None,
    instance: ServerInstance | None = None,
    settle_secs: float = 0.0,
    work_dir: Path | None = None,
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
    if probability is not None:
        cmd.extend(["--probability", str(probability)])
    cmd.append(f"@{queries_file}")

    reset_upstream_counter()
    sampler = (
        ResourceSampler(
            instance,
            interval=0.25,
            work_dir=work_dir,
        )
        if instance
        else None
    )
    if sampler:
        sampler.start()

    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=300)
    finally:
        res_stats = sampler.stop(settle_secs=settle_secs) if sampler else {}

    if proc.returncode != 0 and "{" not in proc.stdout:
        raise RuntimeError(f"dnspyre failed ({proc.returncode}): {proc.stderr[:400]}")

    metrics = parse_dnspyre_json(proc.stdout)
    misses = get_upstream_counter()
    metrics["upstream_misses"] = misses
    total_ok = max(1, metrics["total_requests"] - metrics["total_errors"])
    metrics["cache_hit_ratio_pct"] = round(max(0.0, min(100.0, (1.0 - misses / total_ok) * 100.0)), 2)
    metrics.update(res_stats)
    return metrics


def run_micro_probe(
    mock_upstream_bin: Path,
    load_cpus: str,
    ep: ServerEndpoint,
    queries_file: Path,
    count: int = 5000,
    concurrency: int = 16,
) -> dict[str, Any]:
    """Measure exact sub-millisecond UDP latency percentiles (dnspyre truncates <1ms to 0ms)."""
    cmd = [
        "taskset",
        "-c",
        load_cpus,
        str(mock_upstream_bin.resolve()),
        "--probe",
        "--target",
        f"{ep.host}:{ep.udp_port}",
        "--queries",
        str(queries_file),
        "--count",
        str(count),
        "--concurrency",
        str(concurrency),
    ]
    for attempt in range(2):
        try:
            proc = subprocess.run(cmd, capture_output=True, text=True, timeout=60)
            if proc.returncode == 0 and proc.stdout.strip():
                parsed = json.loads(proc.stdout.strip().splitlines()[-1])
                if parsed.get("samples", 0) > 0:
                    return parsed
            print(
                f"     [warn] micro probe attempt {attempt + 1} got 0 samples "
                f"(rc={proc.returncode}, err={proc.stderr.strip()[:200]})"
            )
        except Exception as exc:
            print(f"     [warn] micro probe attempt {attempt + 1} failed: {exc}")
        time.sleep(0.8)
    return {}


def run_cold_sharded(
    dnspyre_bin: str,
    mock_upstream_bin: Path,
    load_cpus: str,
    ep: ServerEndpoint,
    cold_file: Path,
    work_dir: Path,
    cold_budget: int,
    instance: ServerInstance,
    num_shards: int = 8,
) -> dict[str, Any]:
    """Run disjoint sharded cold queries across parallel dnspyre workers so zero domains repeat."""
    all_lines = [ln.strip() for ln in cold_file.read_text(encoding="utf-8").splitlines() if ln.strip()]
    probe_reserve = min(2000, max(500, len(all_lines) // 6))
    main_pool = all_lines[: min(cold_budget, max(1, len(all_lines) - probe_reserve))]
    probe_pool = all_lines[len(main_pool) : len(main_pool) + probe_reserve] or main_pool[:1000]

    shards_dir = work_dir / "cold_shards"
    shards_dir.mkdir(parents=True, exist_ok=True)
    chunk_size = max(1, (len(main_pool) + num_shards - 1) // num_shards)
    shard_paths: list[Path] = []
    for i in range(num_shards):
        chunk = main_pool[i * chunk_size : (i + 1) * chunk_size]
        if not chunk:
            continue
        sp = shards_dir / f"shard_{i}.txt"
        sp.write_text("\n".join(chunk) + "\n", encoding="utf-8")
        shard_paths.append(sp)

    probe_file = shards_dir / "cold_probe.txt"
    probe_file.write_text("\n".join(probe_pool) + "\n", encoding="utf-8")

    reset_upstream_counter()
    sampler = ResourceSampler(instance, interval=0.25, work_dir=work_dir)
    sampler.start()
    t0 = time.perf_counter()
    procs: list[subprocess.Popen[str]] = []
    try:
        for sp in shard_paths:
            cmd = [
                "taskset",
                "-c",
                load_cpus,
                dnspyre_bin,
                "--server",
                f"{ep.host}:{ep.udp_port}",
                "--concurrency",
                "1",
                "--number",
                "1",
                "--json",
                f"@{sp}",
            ]
            procs.append(subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True))

        shard_results: list[dict[str, Any]] = []
        for p in procs:
            out, err = p.communicate(timeout=180)
            if p.returncode != 0 and "{" not in out:
                raise RuntimeError(f"dnspyre cold shard failed ({p.returncode}): {err[:300]}")
            shard_results.append(parse_dnspyre_json(out))
    finally:
        wall_s = max(0.01, time.perf_counter() - t0)
        res_stats = sampler.stop(settle_secs=1.5)

    total_requests = sum(r["total_requests"] for r in shard_results)
    total_errors = sum(r["total_errors"] for r in shard_results)
    misses = get_upstream_counter()
    total_ok = max(1, total_requests - total_errors)

    merged_rcodes: dict[str, int] = {}
    for r in shard_results:
        for k, v in (r.get("rcodes") or {}).items():
            merged_rcodes[k] = merged_rcodes.get(k, 0) + int(v)
    valid_cnt = int(merged_rcodes.get("NOERROR", 0)) + int(merged_rcodes.get("NXDOMAIN", 0))

    metrics: dict[str, Any] = {
        "total_requests": total_requests,
        "total_errors": total_errors,
        "error_rate_pct": (total_errors / total_requests * 100.0) if total_requests > 0 else 0.0,
        "valid_success_pct": round((valid_cnt / total_requests * 100.0) if total_requests > 0 else 0.0, 2),
        "qps": round(total_requests / wall_s, 2),
        "duration_s": round(wall_s, 3),
        "min_ms": min(r["min_ms"] for r in shard_results),
        "mean_ms": round(sum(r["mean_ms"] for r in shard_results) / len(shard_results), 3),
        "std_ms": round(sum(r["std_ms"] for r in shard_results) / len(shard_results), 3),
        "p10_ms": round(sum(r["p10_ms"] for r in shard_results) / len(shard_results), 3),
        "p25_ms": round(sum(r["p25_ms"] for r in shard_results) / len(shard_results), 3),
        "p50_ms": round(sum(r["p50_ms"] for r in shard_results) / len(shard_results), 3),
        "p75_ms": round(sum(r["p75_ms"] for r in shard_results) / len(shard_results), 3),
        "p90_ms": round(sum(r["p90_ms"] for r in shard_results) / len(shard_results), 3),
        "p95_ms": round(sum(r["p95_ms"] for r in shard_results) / len(shard_results), 3),
        "p99_ms": round(sum(r["p99_ms"] for r in shard_results) / len(shard_results), 3),
        "p999_ms": round(max(r["p999_ms"] for r in shard_results), 3),
        "max_ms": max(r["max_ms"] for r in shard_results),
        "rcodes": merged_rcodes,
        "upstream_misses": misses,
        "cache_hit_ratio_pct": round(max(0.0, min(100.0, (1.0 - misses / total_ok) * 100.0)), 2),
    }
    metrics.update(res_stats)

    # Sub-ms latency probe on reserved fresh cold domains
    probe = run_micro_probe(
        mock_upstream_bin,
        load_cpus,
        ep,
        probe_file,
        count=len(probe_pool),
        concurrency=8,
    )
    if probe.get("samples", 0) > 0:
        for lk in ("min_ms", "mean_ms", "std_ms", "p10_ms", "p25_ms", "p50_ms", "p75_ms", "p90_ms", "p95_ms", "p99_ms", "p999_ms", "max_ms"):
            if lk in probe:
                metrics[lk] = probe[lk]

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
        "min_ms",
        "mean_ms",
        "std_ms",
        "p10_ms",
        "p25_ms",
        "p50_ms",
        "p75_ms",
        "p90_ms",
        "p95_ms",
        "p99_ms",
        "p999_ms",
        "max_ms",
        "error_rate_pct",
        "valid_success_pct",
        "cache_hit_ratio_pct",
        "avg_cpu_pct",
        "peak_cpu_pct",
        "cpu_user_pct",
        "cpu_sys_pct",
        "avg_rss_mb",
        "peak_rss_mb",
        "settled_rss_mb",
        "post_burst_reclaimed_mb",
        "rss_alloc_rate_mb_s",
        "rss_cleanup_rate_mb_s",
        "minflt_per_s",
        "majflt_per_s",
        "vol_ctx_per_s",
        "nonvol_ctx_per_s",
        "max_threads",
        "upstream_misses",
    ]
    out: dict[str, Any] = {"repeats": len(samples), "raw": samples}
    for k in numeric_keys:
        vals = [float(s[k]) for s in samples if k in s and s[k] is not None]
        if not vals:
            continue
        mean = statistics.mean(vals)
        std = statistics.stdev(vals) if len(vals) > 1 else 0.0
        out[k] = round(mean, 3)
        out[f"{k}_std"] = round(std, 3)
        out[f"{k}_min"] = round(min(vals), 3)
        out[f"{k}_max"] = round(max(vals), 3)

    # Aggregate per-core CPU dicts
    for core_field in ("per_core_cpu_pct", "per_core_sys_pct", "per_core_softirq_pct"):
        core_keys: set[str] = set()
        for s in samples:
            core_keys.update((s.get(core_field) or {}).keys())
        if core_keys:
            agg_cores: dict[str, float] = {}
            for ck in sorted(core_keys, key=lambda x: int(x)):
                cvals = [float(s[core_field][ck]) for s in samples if ck in (s.get(core_field) or {})]
                if cvals:
                    agg_cores[ck] = round(statistics.mean(cvals), 2)
            out[core_field] = agg_cores

    # Aggregate time-series timelines onto a common 0.5s grid: [[t, mean, std], ...]
    for tl_field in ("rss_timeline", "cpu_timeline"):
        tl = _aggregate_timeline(samples, tl_field)
        if tl:
            out[tl_field] = tl
    load_durs = [float(s["load_duration_s"]) for s in samples if s.get("load_duration_s")]
    if load_durs:
        out["load_duration_s"] = round(statistics.mean(load_durs), 2)
    return out


def _interp_series(pts: list[list[float]], grid_t: list[float]) -> list[float]:
    if not pts:
        return []
    pts_sorted = sorted(pts, key=lambda p: p[0])
    xs = [float(p[0]) for p in pts_sorted]
    ys = [float(p[1]) for p in pts_sorted]
    out: list[float] = []
    idx = 0
    for t in grid_t:
        if t <= xs[0]:
            out.append(ys[0])
            continue
        if t >= xs[-1]:
            out.append(ys[-1])
            continue
        while idx + 1 < len(xs) and xs[idx + 1] < t:
            idx += 1
        x0, x1 = xs[idx], xs[idx + 1]
        y0, y1 = ys[idx], ys[idx + 1]
        frac = (t - x0) / max(1e-9, x1 - x0)
        out.append(y0 + frac * (y1 - y0))
    return out


def _aggregate_timeline(samples: list[dict[str, Any]], field: str) -> list[list[float]]:
    series = [s.get(field) for s in samples if isinstance(s.get(field), list) and len(s.get(field)) >= 2]
    if not series:
        return []
    max_t = min(max(float(p[0]) for p in pts) for pts in series)
    if max_t <= 0:
        return []
    step = 0.5
    grid: list[float] = []
    cur = 0.0
    while cur <= max_t + 1e-6:
        grid.append(round(cur, 2))
        cur += step
    resampled = [_interp_series(pts, grid) for pts in series]
    out: list[list[float]] = []
    for i, t in enumerate(grid):
        vals = [r[i] for r in resampled]
        mean = statistics.mean(vals)
        std = statistics.stdev(vals) if len(vals) > 1 else 0.0
        out.append([t, round(mean, 2), round(std, 2)])
    return out


def start_single_server(
    server_name: str,
    work_dir: Path,
    server_cpus: str,
    mendako_target: Path | str | None,
    sample_blocked: str | None = None,
) -> ServerInstance:
    starter = SERVER_STARTERS[server_name]
    if server_name == "mendako" or server_name.startswith("mendako-"):
        target = mendako_target or "mendako:bench"
        return starter(
            work_dir,
            server_cpus,
            "127.0.0.1",
            20053,
            target,
            sample_blocked=sample_blocked,
        )
    return starter(work_dir, server_cpus, "127.0.0.1", 20053, sample_blocked=sample_blocked)


PRESET_PROFILES = {
    "quick": {
        "cold_budget": 10_000,
        "hot_dur": "8s",
        "probe_count": 4_000,
        "ramp_steps": [1000, 5000, 15000],
        "ramp_dur": "6s",
        "tr_dur": "6s",
    },
    "balanced": {
        "cold_budget": 32_000,
        "hot_dur": "15s",
        "probe_count": 8_000,
        "ramp_steps": [1000, 2500, 5000, 10000, 20000, 35000, 50000],
        "ramp_dur": "10s",
        "tr_dur": "12s",
    },
    "thorough": {
        "cold_budget": 56_000,
        "hot_dur": "25s",
        "probe_count": 12_000,
        "ramp_steps": [1000, 2500, 5000, 10000, 20000, 35000, 50000, 75000, 100000],
        "ramp_dur": "15s",
        "tr_dur": "15s",
    },
}


def run_one_pass_for_server(
    server_name: str,
    repeat_idx: int,
    work_dir: Path,
    datasets_dir: Path,
    dnspyre_bin: str,
    mock_upstream_bin: Path,
    server_cpus: str,
    load_cpus: str,
    mendako_target: Path | str | None,
    preset: str,
    transports: list[str],
    sample_blocked: str | None = None,
) -> dict[str, Any]:
    prof = PRESET_PROFILES[preset]
    print(f"\n=== [{server_name}] pass #{repeat_idx + 1} (preset={preset}: cold + hot + ramp + transports) ===")
    inst = start_single_server(
        server_name,
        work_dir,
        server_cpus,
        mendako_target,
        sample_blocked=sample_blocked,
    )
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

        # Profile A1: Cold path (disjoint unique domains across 8 workers)
        cold_budget = int(prof["cold_budget"])
        print(f"  -> Profile A1: Cold UDP ({cold_budget} unique queries across 8 shards)", flush=True)
        result["cold"] = run_cold_sharded(
            dnspyre_bin=dnspyre_bin,
            mock_upstream_bin=mock_upstream_bin,
            load_cpus=load_cpus,
            ep=ep,
            cold_file=cold_file,
            work_dir=work_dir,
            cold_budget=cold_budget,
            instance=inst,
        )

        # Profile A2: Hot path warmup + saturated UDP QPS + sub-ms latency probe
        hot_dur = str(prof["hot_dur"])
        run_dnspyre(dnspyre_bin, load_cpus, udp_args, hot_file, concurrency=16, duration="4s")
        print(f"  -> Profile A2: Hot UDP ({hot_dur} + sub-ms probe)", flush=True)
        hot_res = run_dnspyre(
            dnspyre_bin,
            load_cpus,
            udp_args,
            hot_file,
            concurrency=32,
            duration=hot_dur,
            instance=inst,
            settle_secs=2.0,
            work_dir=work_dir,
        )
        hot_probe = run_micro_probe(
            mock_upstream_bin,
            load_cpus,
            ep,
            hot_file,
            count=int(prof["probe_count"]),
            concurrency=16,
        )
        if hot_probe.get("samples", 0) > 0:
            for lk in ("min_ms", "mean_ms", "std_ms", "p10_ms", "p25_ms", "p50_ms", "p75_ms", "p90_ms", "p95_ms", "p99_ms", "p999_ms", "max_ms"):
                if lk in hot_probe:
                    hot_res[lk] = hot_probe[lk]
        result["hot"] = hot_res

        # Profile B: RPS Ramp-up (saturation curve)
        ramp_steps: list[int] = list(prof["ramp_steps"])
        ramp_dur = str(prof["ramp_dur"])
        for r_idx, target_rps in enumerate(ramp_steps, start=1):
            print(f"  -> Profile B [{r_idx}/{len(ramp_steps)}]: Ramp-up target={target_rps} RPS ({ramp_dur})", flush=True)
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
            step_res["step_duration_s"] = int(ramp_dur.rstrip("s"))
            result["ramp"].append(step_res)
            if step_res["error_rate_pct"] > 10.0 or step_res["p99_ms"] > 500.0:
                print(
                    f"     [stop ramp] saturation reached (err={step_res['error_rate_pct']:.1f}%, p99={step_res['p99_ms']:.1f}ms)"
                )
                break

        # Profile C: Transport comparison
        tr_dur = str(prof["tr_dur"])
        for t_idx, proto in enumerate(transports, start=1):
            t_args = transport_target_args(ep, proto)
            if t_args is None:
                continue
            print(f"  -> Profile C [{t_idx}/{len(transports)}]: Transport {proto.upper()} ({tr_dur})", flush=True)
            try:
                result["transports"][proto] = run_dnspyre(
                    dnspyre_bin,
                    load_cpus,
                    t_args,
                    hot_file,
                    concurrency=16,
                    duration=tr_dur,
                    instance=inst,
                    work_dir=work_dir,
                )
            except Exception as exc:
                print(f"     [warn] transport {proto} failed for {server_name}: {exc}")
                result["transports"][proto] = {"error": str(exc)}
    finally:
        inst.stop()
        cleanup_run_dir(inst)

    return result


def summarize_individual_pass(
    pass_idx: int,
    p: dict[str, Any],
    host_info: dict[str, Any] | None = None,
    server_cpus: str | None = None,
    load_cpus: str | None = None,
    timestamp_utc: str | None = None,
) -> dict[str, Any]:
    """Extract compact per-pass metrics without oversized sample timelines."""
    def pick_stage(d: dict[str, Any]) -> dict[str, Any]:
        if not d:
            return {}
        keys = (
            "qps", "duration_s", "total_requests", "total_errors",
            "error_rate_pct", "valid_success_pct", "cache_hit_ratio_pct",
            "upstream_misses", "min_ms", "mean_ms", "std_ms",
            "p50_ms", "p75_ms", "p90_ms", "p95_ms", "p99_ms", "p999_ms", "max_ms",
            "avg_cpu_pct", "peak_cpu_pct", "cpu_user_pct", "cpu_sys_pct",
            "avg_rss_mb", "peak_rss_mb", "settled_rss_mb", "max_threads",
        )
        return {k: d[k] for k in keys if k in d}

    entry: dict[str, Any] = {
        "pass_index": pass_idx,
        "display_name": p.get("display_name", ""),
        "startup_ms": p.get("startup_ms", 0.0),
        "idle_rss_mb": p.get("idle_rss_mb", 0.0),
        "cold": pick_stage(p.get("cold") or {}),
        "hot": pick_stage(p.get("hot") or {}),
        "transports": {
            proto: pick_stage(t_data)
            for proto, t_data in (p.get("transports") or {}).items()
            if isinstance(t_data, dict)
        },
        "ramp": [
            {
                "target_rps": s.get("target_rps", 0),
                **pick_stage(s),
            }
            for s in (p.get("ramp") or [])
        ],
    }
    if host_info:
        entry["host"] = host_info
    if server_cpus:
        entry["server_cpus"] = server_cpus
    if load_cpus:
        entry["load_cpus"] = load_cpus
    if timestamp_utc:
        entry["timestamp_utc"] = timestamp_utc
    return entry


def aggregate_server_passes(
    passes: list[dict[str, Any]],
    host_info: dict[str, Any] | None = None,
    server_cpus: str | None = None,
    load_cpus: str | None = None,
    timestamp_utc: str | None = None,
    pass_index_start: int = 1,
) -> dict[str, Any]:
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
        durs = [float(s["step_duration_s"]) for s in ramp_by_target[target_rps] if s.get("step_duration_s")]
        if durs:
            entry["step_duration_s"] = round(statistics.mean(durs), 2)
        agg_ramp.append(entry)

    all_protos: set[str] = set()
    for p in passes:
        all_protos.update(p["transports"].keys())

    agg_transports: dict[str, Any] = {}
    for proto in sorted(all_protos):
        valid = [p["transports"][proto] for p in passes if proto in p["transports"] and "qps" in p["transports"][proto]]
        if valid:
            agg_transports[proto] = aggregate_metrics(valid)

    out: dict[str, Any] = {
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
        "passes": [
            summarize_individual_pass(
                pass_index_start + i,
                p,
                host_info=host_info,
                server_cpus=server_cpus,
                load_cpus=load_cpus,
                timestamp_utc=timestamp_utc,
            )
            for i, p in enumerate(passes)
        ],
    }
    if host_info:
        out["host"] = host_info
    if server_cpus:
        out["server_cpus"] = server_cpus
    if load_cpus:
        out["load_cpus"] = load_cpus
    if timestamp_utc:
        out["timestamp_utc"] = timestamp_utc
    return out


def format_step_summary_markdown(summary: dict[str, Any]) -> str:
    meta = summary.get("meta", {})
    host = meta.get("host") or {}
    lines = [
        f"## Benchmark Results (`preset={meta.get('preset', '?')}`, `repeats={meta.get('repeats', '?')}`)",
        "",
        f"- **CPU**: `{host.get('cpu_model', '?')}` ({host.get('cpu_cores_total', '?')} vCPU, "
        f"{host.get('cpu_mhz', '?')} MHz, L3 `{host.get('l3_cache') or '—'}`, "
        f"ISA `{', '.join(host.get('cpu_flags_isa') or []) or '—'}`)",
        f"- **Runner / OS**: `{host.get('os', '?')}` (kernel `{host.get('kernel', '?')}`), "
        f"RAM `{host.get('ram_total_gb', '?')} GB`, hypervisor `{host.get('hypervisor') or '—'}`",
        f"- **Pinning**: server `{meta.get('server_cpus', '?')}`, load `{meta.get('load_cpus', '?')}` | **UTC**: `{meta.get('timestamp_utc', '?')}`",
    ]
    for srv_key, srv in (summary.get("servers") or {}).items():
        c, h = srv.get("cold") or {}, srv.get("hot") or {}
        lines.extend([
            "",
            f"### {srv.get('display_name', srv_key)}",
            "",
            f"- **Average**: Cold `{c.get('qps', 0):,.0f} ± {c.get('qps_std', 0):,.0f}` RPS | "
            f"Hot `{h.get('qps', 0):,.0f} ± {h.get('qps_std', 0):,.0f}` RPS | "
            f"p50 `{h.get('p50_ms', 0):.2f}` ms | p99 `{h.get('p99_ms', 0):.2f}` ms | "
            f"CPU `{h.get('avg_cpu_pct', 0):.1f}%/{h.get('peak_cpu_pct', 0):.1f}%` | "
            f"RSS Peak `{h.get('peak_rss_mb', 0):.1f}` MB",
            "",
            "| Pass | Cold RPS | Hot RPS | Hot p50 (ms) | Hot p99 (ms) | Valid % | CPU Avg/Peak | Peak RSS (MB) |",
            "| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
        ])
        for p in srv.get("passes") or []:
            pc, ph = p.get("cold") or {}, p.get("hot") or {}
            lines.append(
                f"| #{p.get('pass_index', '?')} | {pc.get('qps', 0):,.0f} | {ph.get('qps', 0):,.0f} | "
                f"{ph.get('p50_ms', 0):.2f} | {ph.get('p99_ms', 0):.2f} | {ph.get('valid_success_pct', 0):.1f}% | "
                f"{ph.get('avg_cpu_pct', 0):.1f}% / {ph.get('peak_cpu_pct', 0):.1f}% | {ph.get('peak_rss_mb', 0):.1f} |"
            )
    return "\n".join(lines) + "\n"


def main() -> None:
    parser = argparse.ArgumentParser(description="Run DNS benchmark suite")
    parser.add_argument("--work-dir", type=Path, default=Path("benchmarks/work"))
    parser.add_argument("--out-dir", type=Path, default=Path("benchmarks/results"))
    parser.add_argument(
        "--preset",
        "--mode",
        dest="preset",
        choices=["quick", "balanced", "thorough", "full"],
        default="balanced",
    )
    parser.add_argument(
        "--servers",
        default="mendako,adguard,technitium,pihole,coredns,unbound",
    )
    parser.add_argument("--transports", default="udp,tcp,dot,doh,doq")
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--pass-index", type=int, default=1)
    parser.add_argument("--cooldown-secs", type=int, default=30)
    parser.add_argument("--shuffle-servers", action=argparse.BooleanOptionalAction, default=False)
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--server-cpus", default="0-1")
    parser.add_argument("--load-cpus", default="2-3")
    parser.add_argument("--upstream-delay-ms", type=int, default=0)
    parser.add_argument("--dnspyre-bin", default="dnspyre")
    parser.add_argument("--mock-upstream-bin", type=Path, default=Path("benchmarks/work/mock-upstream"))
    parser.add_argument("--mendako-image", default="mendako:bench")
    parser.add_argument("--mendako-dll", type=Path, default=None)
    parser.add_argument("--summary-name", default="summary.json")
    parser.add_argument("--step-summary", type=Path, default=None)
    args = parser.parse_args()

    mendako_target: Path | str = args.mendako_dll.resolve() if args.mendako_dll else args.mendako_image

    preset = "thorough" if args.preset == "full" else args.preset
    work_dir = args.work_dir.resolve()
    datasets_dir = work_dir / "datasets"
    out_dir = args.out_dir.resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    meta_path = datasets_dir / "datasets_meta.json"
    sample_blocked = None
    if meta_path.exists():
        sample_blocked = json.loads(meta_path.read_text(encoding="utf-8")).get("sample_blocked_domain")

    servers = [s.strip().lower() for s in args.servers.split(",") if s.strip() in SERVER_STARTERS]
    transports = [t.strip().lower() for t in args.transports.split(",") if t.strip()]
    rng = random.Random(args.seed)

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
    pass_orders: list[list[str]] = []
    total_runs = max(1, args.repeats * len(servers))
    completed_runs = 0
    active_run_secs = 0.0
    suite_started_ts = time.perf_counter()

    def fmt_dur(secs: float) -> str:
        s = max(0, int(secs))
        m, s = divmod(s, 60)
        h, m = divmod(m, 60)
        if h > 0:
            return f"{h}h{m:02d}m{s:02d}s"
        return f"{m}m{s:02d}s" if m > 0 else f"{s}s"

    try:
        wait_for_http("http://127.0.0.1:20080/health", timeout_s=20)
        print(
            f"\n[suite] starting {total_runs} benchmark runs ({args.repeats} passes x {len(servers)} servers, preset={preset})",
            flush=True,
        )
        for rep in range(args.repeats):
            if rep > 0 and args.cooldown_secs > 0:
                print(
                    f"\n[cooldown] waiting {args.cooldown_secs}s before pass {rep + 1}/{args.repeats} "
                    f"(completed={completed_runs}/{total_runs}, remaining={total_runs - completed_runs})...",
                    flush=True,
                )
                time.sleep(args.cooldown_secs)
            order = list(servers)
            if args.shuffle_servers:
                rng.shuffle(order)
            pass_orders.append(order)
            print(f"\n[pass {rep + 1}/{args.repeats}] execution order: {' -> '.join(order)}", flush=True)
            for srv_idx, server_name in enumerate(order, start=1):
                elapsed = time.perf_counter() - suite_started_ts
                remaining_after = total_runs - completed_runs - 1
                if completed_runs > 0:
                    avg_run = active_run_secs / completed_runs
                    rem_cd = max(0, args.repeats - rep - 1) * max(0, args.cooldown_secs)
                    eta_txt = f" | ETA ~{fmt_dur(avg_run * (remaining_after + 1) + rem_cd)}"
                else:
                    eta_txt = ""
                print(
                    f"\n[progress {completed_runs + 1}/{total_runs} ({completed_runs / total_runs * 100:.1f}%)] "
                    f"starting {server_name} (pass {rep + 1}/{args.repeats}, server {srv_idx}/{len(order)}, "
                    f"left after this={remaining_after}) | elapsed={fmt_dur(elapsed)}{eta_txt}",
                    flush=True,
                )
                run_t0 = time.perf_counter()
                try:
                    pass_res = run_one_pass_for_server(
                        server_name=server_name,
                        repeat_idx=rep,
                        work_dir=work_dir,
                        datasets_dir=datasets_dir,
                        dnspyre_bin=args.dnspyre_bin,
                        mock_upstream_bin=args.mock_upstream_bin,
                        server_cpus=args.server_cpus,
                        load_cpus=args.load_cpus,
                        mendako_target=mendako_target,
                        preset=preset,
                        transports=transports,
                        sample_blocked=sample_blocked,
                    )
                    passes_by_server[server_name].append(pass_res)
                except Exception as exc:
                    print(f"[error] {server_name} pass #{rep + 1} failed: {exc}", flush=True)
                finally:
                    run_dur = time.perf_counter() - run_t0
                    active_run_secs += run_dur
                    completed_runs += 1
                    elapsed_now = time.perf_counter() - suite_started_ts
                    left_now = total_runs - completed_runs
                    avg_run = active_run_secs / completed_runs
                    rem_cd = max(0, args.repeats - rep - 1) * max(0, args.cooldown_secs)
                    eta_left = fmt_dur(avg_run * left_now + rem_cd) if left_now > 0 else "0s"
                    print(
                        f"[done {completed_runs}/{total_runs} ({completed_runs / total_runs * 100:.1f}%)] "
                        f"{server_name} finished in {fmt_dur(run_dur)} | remaining={left_now} runs | "
                        f"elapsed={fmt_dur(elapsed_now)} | ETA ~{eta_left}",
                        flush=True,
                    )

        host_info = collect_host_info(args.mendako_image if not args.mendako_dll else None)
        ts_utc = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
        summary = {
            "meta": {
                "preset": preset,
                "repeats": args.repeats,
                "pass_index": args.pass_index,
                "cooldown_secs": args.cooldown_secs,
                "shuffle_servers": args.shuffle_servers,
                "seed": args.seed,
                "pass_orders": pass_orders,
                "server_cpus": args.server_cpus,
                "server_cpu_ids": parse_cpu_list(args.server_cpus),
                "load_cpus": args.load_cpus,
                "upstream_delay_ms": args.upstream_delay_ms,
                "timestamp_utc": ts_utc,
                "host": host_info,
            },
            "servers": {
                s: aggregate_server_passes(
                    passes,
                    host_info=host_info,
                    server_cpus=args.server_cpus,
                    load_cpus=args.load_cpus,
                    timestamp_utc=ts_utc,
                    pass_index_start=args.pass_index,
                )
                for s, passes in passes_by_server.items()
                if passes
            },
        }
        summary_out = out_dir / args.summary_name
        summary_out.write_text(
            json.dumps(summary, indent=2), encoding="utf-8"
        )
        print(f"\nSaved benchmark summary to {summary_out}")
        if args.step_summary:
            with args.step_summary.open("a", encoding="utf-8") as fp:
                fp.write(format_step_summary_markdown(summary))
        if not summary["servers"]:
            raise RuntimeError("No DNS servers completed a benchmark pass cleanly.")
    finally:
        mock_proc.terminate()
        try:
            mock_proc.wait(timeout=5)
        except Exception:
            mock_proc.kill()
        mock_log.close()


if __name__ == "__main__":
    main()
