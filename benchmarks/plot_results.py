#!/usr/bin/env python3
"""Generate publication-quality Matplotlib/Seaborn charts and detailed Markdown report from summary.json."""

from __future__ import annotations

import argparse
import json
from pathlib import Path
from typing import Any

import matplotlib.pyplot as plt
import numpy as np
import seaborn as sns

PALETTE = {
    "mendako": "#68B67B",
    "adguard": "#52A8FF",
    "technitium": "#A78BFA",
    "pihole": "#F43F5E",
    "coredns": "#F59E0B",
    "unbound": "#2DD4BF",
}

TRANSPORT_ORDER = ["udp", "tcp", "dot", "doh", "doq"]


def setup_theme() -> None:
    sns.set_theme(style="whitegrid", context="notebook")
    plt.rcParams.update(
        {
            "figure.facecolor": "#121212",
            "axes.facecolor": "#181818",
            "axes.edgecolor": "#333333",
            "axes.labelcolor": "#e4e4e7",
            "text.color": "#f4f4f5",
            "xtick.color": "#d4d4d8",
            "ytick.color": "#d4d4d8",
            "grid.color": "#2a2a2a",
            "grid.linestyle": "--",
            "grid.linewidth": 0.7,
            "legend.facecolor": "#1e1e1e",
            "legend.edgecolor": "#333333",
            "savefig.facecolor": "#121212",
            "savefig.dpi": 160,
        }
    )


def plot_cold_vs_hot(servers: dict[str, Any], out_dir: Path) -> None:
    names = list(servers.keys())
    labels = [servers[s]["display_name"] for s in names]
    cold_qps = [servers[s].get("cold", {}).get("qps", 0) for s in names]
    cold_err = [servers[s].get("cold", {}).get("qps_std", 0) for s in names]
    hot_qps = [servers[s].get("hot", {}).get("qps", 0) for s in names]
    hot_err = [servers[s].get("hot", {}).get("qps_std", 0) for s in names]
    hot_hits = [servers[s].get("hot", {}).get("cache_hit_ratio_pct", 0) for s in names]

    x = np.arange(len(names))
    width = 0.36

    fig, ax = plt.subplots(figsize=(11.5, 5.8))
    bars1 = ax.bar(x - width / 2, cold_qps, width, yerr=cold_err, capsize=4, label="Cold Cache", color="#3b82f6", alpha=0.88)
    bars2 = ax.bar(x + width / 2, hot_qps, width, yerr=hot_err, capsize=4, label="Hot Cache (Zipf)", color="#68b67b", alpha=0.92)

    for b in bars1:
        h = b.get_height()
        if h > 0:
            ax.annotate(
                f"{h:,.0f}",
                xy=(b.get_x() + b.get_width() / 2, h),
                xytext=(0, 4),
                textcoords="offset points",
                ha="center",
                va="bottom",
                fontsize=8,
                color="#cbd5e1",
            )
    for b, hit in zip(bars2, hot_hits):
        h = b.get_height()
        if h > 0:
            ax.annotate(
                f"{h:,.0f}\n({hit:.0f}% hit)",
                xy=(b.get_x() + b.get_width() / 2, h),
                xytext=(0, 4),
                textcoords="offset points",
                ha="center",
                va="bottom",
                fontsize=8,
                color="#e4e4e7",
            )

    ax.set_title("Cold vs Hot Cache Throughput (UDP, mean ± std)", pad=12, fontweight="bold")
    ax.set_ylabel("Requests / sec (RPS)")
    ax.set_xticks(x)
    ax.set_xticklabels(labels)
    ax.legend()
    fig.tight_layout()
    fig.savefig(out_dir / "01_cold_vs_hot_qps.png")
    plt.close(fig)


def plot_ramp(servers: dict[str, Any], out_dir: Path) -> None:
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(13.5, 5.5))

    for key, srv in servers.items():
        ramp = srv.get("ramp") or []
        if not ramp:
            continue
        xs = [r["target_rps"] for r in ramp]
        p50 = [r.get("p50_ms", 0) for r in ramp]
        p99 = [r.get("p99_ms", 0) for r in ramp]
        p99_std = [r.get("p99_ms_std", 0) for r in ramp]
        actual_qps = [r.get("qps", 0) for r in ramp]
        color = PALETTE.get(key, "#a1a1aa")
        label = srv["display_name"]

        ax1.plot(xs, p99, marker="o", linewidth=2, color=color, label=f"{label} p99")
        ax1.fill_between(
            xs,
            np.maximum(0, np.array(p99) - np.array(p99_std)),
            np.array(p99) + np.array(p99_std),
            color=color,
            alpha=0.14,
        )
        ax1.plot(xs, p50, linestyle=":", marker=".", linewidth=1.4, color=color, alpha=0.8)
        ax2.plot(xs, actual_qps, marker="s", linewidth=2, color=color, label=label)

    all_targets = sorted({r["target_rps"] for srv in servers.values() for r in srv.get("ramp", [])})
    if all_targets:
        ax2.plot(all_targets, all_targets, linestyle="--", color="#71717a", linewidth=1.2, label="Ideal 1:1")

    ax1.set_title("Latency vs Target RPS (solid=p99, dotted=p50)", fontweight="bold")
    ax1.set_xlabel("Target RPS")
    ax1.set_ylabel("Latency (ms)")
    ax1.set_xscale("log")
    ax1.legend(fontsize=8)

    ax2.set_title("Achieved RPS vs Target RPS (Saturation)", fontweight="bold")
    ax2.set_xlabel("Target RPS")
    ax2.set_ylabel("Achieved RPS")
    ax2.set_xscale("log")
    ax2.set_yscale("log")
    ax2.legend(fontsize=8)

    fig.tight_layout()
    fig.savefig(out_dir / "02_ramp_latency_vs_rps.png")
    plt.close(fig)


def plot_transports(servers: dict[str, Any], out_dir: Path) -> None:
    protos = [p for p in TRANSPORT_ORDER if any(p in srv.get("transports", {}) for srv in servers.values())]
    if not protos:
        return

    names = list(servers.keys())
    x = np.arange(len(protos))
    width = 0.8 / max(1, len(names))

    fig, (ax1, ax2) = plt.subplots(2, 1, figsize=(12, 8), sharex=True)
    for idx, key in enumerate(names):
        srv = servers[key]
        color = PALETTE.get(key, "#a1a1aa")
        offset = (idx - (len(names) - 1) / 2.0) * width
        qps_vals = [srv.get("transports", {}).get(p, {}).get("qps", 0) for p in protos]
        qps_err = [srv.get("transports", {}).get(p, {}).get("qps_std", 0) for p in protos]
        p95_vals = [srv.get("transports", {}).get(p, {}).get("p95_ms", 0) for p in protos]

        ax1.bar(x + offset, qps_vals, width, yerr=qps_err, capsize=2.5, label=srv["display_name"], color=color)
        ax2.bar(x + offset, p95_vals, width, label=srv["display_name"], color=color)

    ax1.set_title("Transport Comparison: Throughput (RPS) & p95 Latency", fontweight="bold")
    ax1.set_ylabel("RPS")
    ax1.legend(ncol=min(3, len(names)), fontsize=8)

    ax2.set_ylabel("p95 Latency (ms)")
    ax2.set_xticks(x)
    ax2.set_xticklabels([p.upper() for p in protos])

    fig.tight_layout()
    fig.savefig(out_dir / "03_transports_comparison.png")
    plt.close(fig)


def plot_detailed_percentiles(servers: dict[str, Any], out_dir: Path) -> None:
    pct_keys = [
        ("min_ms", "min"),
        ("p10_ms", "p10"),
        ("p25_ms", "p25"),
        ("p50_ms", "p50"),
        ("p75_ms", "p75"),
        ("p90_ms", "p90"),
        ("p95_ms", "p95"),
        ("p99_ms", "p99"),
        ("p999_ms", "p99.9"),
        ("max_ms", "max"),
    ]
    xs = np.arange(len(pct_keys))

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(14.5, 5.8))
    for phase, ax, title in [
        ("hot", ax1, "Hot Cache Latency Percentile Ladder (UDP)"),
        ("cold", ax2, "Cold Cache Latency Percentile Ladder (UDP)"),
    ]:
        for key, srv in servers.items():
            metrics = srv.get(phase, {})
            if not metrics:
                continue
            vals = [max(0.01, float(metrics.get(pk, 0.0))) for pk, _ in pct_keys]
            ax.plot(
                xs,
                vals,
                marker="o",
                linewidth=2,
                color=PALETTE.get(key, "#a1a1aa"),
                label=f"{srv['display_name']} (mean={metrics.get('mean_ms', 0):.2f}ms)",
            )
        ax.set_title(title, fontweight="bold")
        ax.set_yscale("log")
        ax.set_ylabel("Latency (ms, log scale)")
        ax.set_xticks(xs)
        ax.set_xticklabels([lbl for _, lbl in pct_keys], rotation=20)
        ax.legend(fontsize=8)

    fig.tight_layout()
    fig.savefig(out_dir / "04_latency_percentiles_detailed.png")
    plt.close(fig)


def plot_cpu_per_core_and_split(servers: dict[str, Any], meta: dict[str, Any], out_dir: Path) -> None:
    names = list(servers.keys())
    labels = [servers[s]["display_name"] for s in names]

    # Collect pinned core IDs seen in data or meta
    core_ids_set: set[str] = {str(c) for c in (meta.get("server_cpu_ids") or [])}
    for s in names:
        core_ids_set.update((servers[s].get("hot", {}).get("per_core_cpu_pct") or {}).keys())
    core_ids = sorted(core_ids_set, key=lambda c: int(c)) or ["0"]

    x = np.arange(len(names))
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(14, 5.6))

    # Left: Per-core CPU load under Hot Load
    core_w = 0.78 / max(1, len(core_ids))
    core_colors = ["#38bdf8", "#68b67b", "#a78bfa", "#f59e0b", "#f43f5e", "#2dd4bf"]
    for idx, cid in enumerate(core_ids):
        vals = [
            float(servers[s].get("hot", {}).get("per_core_cpu_pct", {}).get(cid, 0.0))
            for s in names
        ]
        offset = (idx - (len(core_ids) - 1) / 2.0) * core_w
        bars = ax1.bar(
            x + offset,
            vals,
            core_w,
            label=f"Core {cid}",
            color=core_colors[idx % len(core_colors)],
        )
        for b in bars:
            h = b.get_height()
            if h > 0:
                ax1.annotate(
                    f"{h:.0f}%",
                    xy=(b.get_x() + b.get_width() / 2, h),
                    xytext=(0, 3),
                    textcoords="offset points",
                    ha="center",
                    fontsize=7.5,
                )

    ax1.set_title("Per-Core Process CPU Load (Hot Cache UDP)", fontweight="bold")
    ax1.set_ylabel("CPU Core Load (%)")
    ax1.set_xticks(x)
    ax1.set_xticklabels(labels, rotation=15)
    ax1.legend()

    # Right: User vs Kernel (Sys) CPU split + context switches info
    user_vals = [float(servers[s].get("hot", {}).get("cpu_user_pct", 0.0)) for s in names]
    sys_vals = [float(servers[s].get("hot", {}).get("cpu_sys_pct", 0.0)) for s in names]
    w = 0.5
    ax2.bar(x, user_vals, w, label="User Space CPU %", color="#68b67b")
    ax2.bar(x, sys_vals, w, bottom=user_vals, label="Kernel (Sys) CPU %", color="#f59e0b")
    for idx, (u, k) in enumerate(zip(user_vals, sys_vals)):
        tot = u + k
        if tot > 0:
            ax2.annotate(
                f"{tot:.0f}%",
                xy=(x[idx], tot),
                xytext=(0, 3),
                textcoords="offset points",
                ha="center",
                fontsize=8,
            )

    ax2.set_title("Total Process CPU Split: User vs Kernel (%)", fontweight="bold")
    ax2.set_ylabel("Total Process CPU % (100% = 1 full core)")
    ax2.set_xticks(x)
    ax2.set_xticklabels(labels, rotation=15)
    ax2.legend()

    fig.tight_layout()
    fig.savefig(out_dir / "05_cpu_per_core_and_split.png")
    plt.close(fig)


def plot_memory_alloc_and_cleanup(servers: dict[str, Any], out_dir: Path) -> None:
    names = list(servers.keys())
    labels = [servers[s]["display_name"] for s in names]
    x = np.arange(len(names))

    idle_mem = [float(servers[s].get("idle_rss_mb", 0.0)) for s in names]
    avg_mem = [float(servers[s].get("hot", {}).get("avg_rss_mb", 0.0)) for s in names]
    peak_mem = [float(servers[s].get("hot", {}).get("peak_rss_mb", 0.0)) for s in names]
    settled_mem = [float(servers[s].get("hot", {}).get("settled_rss_mb", 0.0)) for s in names]

    alloc_rate = [float(servers[s].get("hot", {}).get("rss_alloc_rate_mb_s", 0.0)) for s in names]
    cleanup_rate = [float(servers[s].get("hot", {}).get("rss_cleanup_rate_mb_s", 0.0)) for s in names]
    minflt = [float(servers[s].get("hot", {}).get("minflt_per_s", 0.0)) for s in names]

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(14.5, 5.8))

    w = 0.2
    ax1.bar(x - 1.5 * w, idle_mem, w, label="Idle RSS", color="#64748b")
    ax1.bar(x - 0.5 * w, avg_mem, w, label="Mean RSS (Load)", color="#38bdf8")
    ax1.bar(x + 0.5 * w, peak_mem, w, label="Peak RSS", color="#f59e0b")
    ax1.bar(x + 1.5 * w, settled_mem, w, label="Settled Post-Burst", color="#68b67b")
    ax1.set_title("Memory Footprint Lifecycle (RSS MB)", fontweight="bold")
    ax1.set_ylabel("Memory (MB)")
    ax1.set_xticks(x)
    ax1.set_xticklabels(labels, rotation=15)
    ax1.legend(fontsize=8)

    w2 = 0.34
    ax2.bar(x - w2 / 2, alloc_rate, w2, label="RSS Growth / Alloc Rate (MB/s)", color="#f43f5e")
    ax2.bar(x + w2 / 2, cleanup_rate, w2, label="RSS Reclaim / Cleanup Rate (MB/s)", color="#2dd4bf")
    ax2.set_title("OS Memory Churn & Cleanup Rate + Minor Page Faults/s", fontweight="bold")
    ax2.set_ylabel("MB / sec")
    ax2.set_xticks(x)
    ax2.set_xticklabels(labels, rotation=15)
    ax2.legend(loc="upper left", fontsize=8)

    ax2_twin = ax2.twinx()
    ax2_twin.plot(x, minflt, color="#fbbf24", marker="D", linewidth=1.8, linestyle="--", label="Minor Faults/s")
    ax2_twin.set_ylabel("Minor Page Faults / sec", color="#fbbf24")
    ax2_twin.tick_params(axis="y", colors="#fbbf24")
    ax2_twin.legend(loc="upper right", fontsize=8)

    fig.tight_layout()
    fig.savefig(out_dir / "06_memory_alloc_and_cleanup.png")
    plt.close(fig)


def plot_mendako_dotnet_gc(servers: dict[str, Any], out_dir: Path) -> bool:
    mendako = servers.get("mendako")
    if not mendako:
        return False

    phases: list[tuple[str, dict[str, Any]]] = []
    if "dotnet_alloc_rate_mb_s" in mendako.get("cold", {}):
        phases.append(("Cold UDP", mendako["cold"]))
    if "dotnet_alloc_rate_mb_s" in mendako.get("hot", {}):
        phases.append(("Hot UDP", mendako["hot"]))
    for proto in TRANSPORT_ORDER:
        tr = mendako.get("transports", {}).get(proto, {})
        if "dotnet_alloc_rate_mb_s" in tr:
            phases.append((proto.upper(), tr))

    if not phases:
        return False

    p_labels = [p for p, _ in phases]
    x = np.arange(len(phases))
    alloc_rates = [d.get("dotnet_alloc_rate_mb_s", 0.0) for _, d in phases]
    cleanup_rates = [d.get("dotnet_gc_cleanup_rate_mb_s", 0.0) for _, d in phases]
    gen0 = [d.get("dotnet_gen0_gc_per_s", 0.0) for _, d in phases]
    gen1 = [d.get("dotnet_gen1_gc_per_s", 0.0) for _, d in phases]
    gen2 = [d.get("dotnet_gen2_gc_per_s", 0.0) for _, d in phases]
    gc_time = [d.get("dotnet_time_in_gc_pct", 0.0) for _, d in phases]

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(13.5, 5.4))
    w = 0.35
    ax1.bar(x - w / 2, alloc_rates, w, label="Managed Alloc Rate (MB/s)", color="#52A8FF")
    ax1.bar(x + w / 2, cleanup_rates, w, label="GC Cleanup Rate (MB/s)", color="#68B67B")
    ax1.set_title("Mendako .NET Managed Allocation vs GC Cleanup Rate", fontweight="bold")
    ax1.set_ylabel("MB / sec")
    ax1.set_xticks(x)
    ax1.set_xticklabels(p_labels)
    ax1.legend()

    ax2.bar(x, gen0, 0.45, label="Gen 0 GC / sec", color="#2dd4bf")
    ax2.bar(x, gen1, 0.45, bottom=gen0, label="Gen 1 GC / sec", color="#f59e0b")
    bot2 = [a + b for a, b in zip(gen0, gen1)]
    ax2.bar(x, gen2, 0.45, bottom=bot2, label="Gen 2 GC / sec", color="#f43f5e")
    ax2.set_title("Mendako .NET GC Collections/s & % Time in GC", fontweight="bold")
    ax2.set_ylabel("GC Collections / sec")
    ax2.set_xticks(x)
    ax2.set_xticklabels(p_labels)
    ax2.legend(loc="upper left", fontsize=8)

    ax2_t = ax2.twinx()
    ax2_t.plot(x, gc_time, color="#e4e4e7", marker="o", linewidth=2, label="% Time in GC")
    ax2_t.set_ylabel("% Time in GC")
    ax2_t.legend(loc="upper right", fontsize=8)

    fig.tight_layout()
    fig.savefig(out_dir / "07_mendako_dotnet_gc.png")
    plt.close(fig)
    return True


def write_markdown_report(summary: dict[str, Any], out_dir: Path) -> None:
    meta = summary.get("meta", {})
    servers = summary.get("servers", {})

    pass_orders = meta.get("pass_orders") or []
    orders_str = " | ".join(
        f"Pass {idx + 1}: `{' -> '.join(order)}`" for idx, order in enumerate(pass_orders)
    )

    lines = [
        "# DNS Benchmark Report (Release / Preset)",
        "",
        f"- **Preset**: `{meta.get('preset', meta.get('mode'))}` | **Repeats**: `{meta.get('repeats')}` | **Cooldown**: `{meta.get('cooldown_secs')}s` | **Shuffled**: `{meta.get('shuffle_servers')}` (seed `{meta.get('seed')}`)",
        f"- **CPU Pinning**: server cores `{meta.get('server_cpus')}`, generator+mock `{meta.get('load_cpus')}` | **Upstream delay**: `{meta.get('upstream_delay_ms')}ms`",
    ]
    if orders_str:
        lines.append(f"- **Execution Order**: {orders_str}")

    lines.extend([
        "",
        "## 1. Cold vs Hot Cache Throughput & Hit Ratio (UDP)",
        "",
        "| Server | Cold RPS (mean ± σ) | Cold p95 (ms) | Cold Hit % | Hot RPS (mean ± σ) | Hot Hit % | Valid % | Startup (ms) |",
        "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
    ])

    for key, srv in servers.items():
        cold = srv.get("cold", {})
        hot = srv.get("hot", {})
        lines.append(
            f"| {srv['display_name']} "
            f"| {cold.get('qps', 0):,.0f} ± {cold.get('qps_std', 0):,.0f} "
            f"| {cold.get('p95_ms', 0):.3f} "
            f"| {cold.get('cache_hit_ratio_pct', 0):.1f}% "
            f"| {hot.get('qps', 0):,.0f} ± {hot.get('qps_std', 0):,.0f} "
            f"| {hot.get('cache_hit_ratio_pct', 0):.1f}% "
            f"| {hot.get('valid_success_pct', 100.0):.1f}% "
            f"| {srv.get('startup_ms', 0):,.0f} |"
        )

    lines.extend([
        "",
        "## 2. Detailed Latency Percentiles — Hot Cache UDP (ms)",
        "",
        "| Server | Min | Mean | Std | p50 | p75 | p90 | p95 | p99 | p99.9 | Max |",
        "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
    ])
    for key, srv in servers.items():
        h = srv.get("hot", {})
        lines.append(
            f"| {srv['display_name']} "
            f"| {h.get('min_ms', 0):.3f} | {h.get('mean_ms', 0):.3f} | {h.get('std_ms', 0):.3f} "
            f"| {h.get('p50_ms', 0):.3f} | {h.get('p75_ms', 0):.3f} | {h.get('p90_ms', 0):.3f} "
            f"| {h.get('p95_ms', 0):.3f} | {h.get('p99_ms', 0):.3f} | {h.get('p999_ms', 0):.3f} | {h.get('max_ms', 0):.3f} |"
        )

    lines.extend([
        "",
        "## 3. CPU Cores, Memory Footprint & Allocation / Cleanup Rates (Hot Load)",
        "",
        "| Server | Avg CPU % | Peak CPU % | User / Sys % | Per-Core Load | Idle / Mean / Peak / Settled RSS (MB) | RSS Alloc / Cleanup (MB/s) | Minor Faults/s | Max Threads |",
        "| --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: |",
    ])
    for key, srv in servers.items():
        h = srv.get("hot", {})
        cores = h.get("per_core_cpu_pct") or {}
        cores_str = ", ".join(f"c{k}:{v:.0f}%" for k, v in cores.items()) or "n/a"
        lines.append(
            f"| {srv['display_name']} "
            f"| {h.get('avg_cpu_pct', 0):.1f}% "
            f"| {h.get('peak_cpu_pct', 0):.1f}% "
            f"| {h.get('cpu_user_pct', 0):.0f}% / {h.get('cpu_sys_pct', 0):.0f}% "
            f"| {cores_str} "
            f"| {srv.get('idle_rss_mb', 0):.1f} / {h.get('avg_rss_mb', 0):.1f} / {h.get('peak_rss_mb', 0):.1f} / {h.get('settled_rss_mb', 0):.1f} "
            f"| {h.get('rss_alloc_rate_mb_s', 0):.2f} / {h.get('rss_cleanup_rate_mb_s', 0):.2f} "
            f"| {h.get('minflt_per_s', 0):,.0f} "
            f"| {h.get('max_threads', 0):.0f} |"
        )

    mendako = servers.get("mendako")
    if mendako and "dotnet_alloc_rate_mb_s" in mendako.get("hot", {}):
        lines.extend([
            "",
            "## 4. Mendako .NET Runtime Allocation & GC Cleanup (`dotnet-counters`)",
            "",
            "| Phase | Managed Alloc Rate (MB/s) | GC Cleanup Rate (MB/s) | GC Heap (MB) | LOH (MB) | Gen0 / s | Gen1 / s | Gen2 / s | % Time in GC | ThreadPool Threads |",
            "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
        ])
        rows = [("Cold UDP", mendako.get("cold", {})), ("Hot UDP", mendako.get("hot", {}))]
        for proto in TRANSPORT_ORDER:
            if proto in mendako.get("transports", {}):
                rows.append((proto.upper(), mendako["transports"][proto]))
        for label, d in rows:
            if "dotnet_alloc_rate_mb_s" not in d:
                continue
            lines.append(
                f"| {label} "
                f"| {d.get('dotnet_alloc_rate_mb_s', 0):.2f} "
                f"| {d.get('dotnet_gc_cleanup_rate_mb_s', 0):.2f} "
                f"| {d.get('dotnet_gc_heap_mb', 0):.1f} "
                f"| {d.get('dotnet_loh_mb', 0):.1f} "
                f"| {d.get('dotnet_gen0_gc_per_s', 0):.2f} "
                f"| {d.get('dotnet_gen1_gc_per_s', 0):.2f} "
                f"| {d.get('dotnet_gen2_gc_per_s', 0):.2f} "
                f"| {d.get('dotnet_time_in_gc_pct', 0):.2f}% "
                f"| {d.get('dotnet_tp_threads', 0):.0f} |"
            )

    lines.extend(["", "## 5. Transport Comparison (Hot Zipf RPS / p95 ms)", ""])
    lines.append("| Server | UDP | TCP | DoT | DoH | DoQ |")
    lines.append("| --- | ---: | ---: | ---: | ---: | ---: |")

    for key, srv in servers.items():
        tr = srv.get("transports", {})
        cells = []
        for proto in TRANSPORT_ORDER:
            if proto in tr:
                cells.append(f"{tr[proto].get('qps', 0):,.0f} / {tr[proto].get('p95_ms', 0):.1f}ms")
            else:
                cells.append("n/a")
        lines.append(f"| {srv['display_name']} | " + " | ".join(cells) + " |")

    (out_dir / "REPORT.md").write_text("\n".join(lines) + "\n", encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser(description="Plot DNS benchmark charts")
    parser.add_argument("--results-dir", type=Path, default=Path("benchmarks/results"))
    args = parser.parse_args()

    results_dir = args.results_dir.resolve()
    summary_path = results_dir / "summary.json"
    summary = json.loads(summary_path.read_text(encoding="utf-8"))
    servers = summary.get("servers", {})
    meta = summary.get("meta", {})
    if not servers:
        print("No server results found in summary.json")
        return

    setup_theme()
    plot_cold_vs_hot(servers, results_dir)
    plot_ramp(servers, results_dir)
    plot_transports(servers, results_dir)
    plot_detailed_percentiles(servers, results_dir)
    plot_cpu_per_core_and_split(servers, meta, results_dir)
    plot_memory_alloc_and_cleanup(servers, results_dir)
    has_gc = plot_mendako_dotnet_gc(servers, results_dir)
    write_markdown_report(summary, results_dir)
    chart_count = 7 if has_gc else 6
    print(f"Generated {chart_count} charts + REPORT.md in {results_dir}")


if __name__ == "__main__":
    main()
