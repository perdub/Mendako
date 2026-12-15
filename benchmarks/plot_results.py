#!/usr/bin/env python3
"""Generate publication-quality Matplotlib/Seaborn charts and Markdown summary from summary.json."""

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
    cold_qps = [servers[s]["cold"].get("qps", 0) for s in names]
    cold_err = [servers[s]["cold"].get("qps_std", 0) for s in names]
    hot_qps = [servers[s]["hot"].get("qps", 0) for s in names]
    hot_err = [servers[s]["hot"].get("qps_std", 0) for s in names]

    x = np.arange(len(names))
    width = 0.36

    fig, ax = plt.subplots(figsize=(11, 5.5))
    bars1 = ax.bar(x - width / 2, cold_qps, width, yerr=cold_err, capsize=4, label="Cold Cache", color="#3b82f6", alpha=0.88)
    bars2 = ax.bar(x + width / 2, hot_qps, width, yerr=hot_err, capsize=4, label="Hot Cache (Zipf)", color="#68b67b", alpha=0.92)

    for b in [*bars1, *bars2]:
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
                color="#e4e4e7",
            )

    ax.set_title("Cold vs Hot Cache Throughput (UDP, mean ± std)", pad=12, fontweight="bold")
    ax.set_ylabel("Queries / sec (QPS)")
    ax.set_xticks(x)
    ax.set_xticklabels(labels)
    ax.legend()
    fig.tight_layout()
    fig.savefig(out_dir / "01_cold_vs_hot_qps.png")
    plt.close(fig)


def plot_ramp(servers: dict[str, Any], out_dir: Path) -> None:
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(13.5, 5.4))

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

    # Ideal diagonal line y = x on throughput plot
    all_targets = sorted({r["target_rps"] for srv in servers.values() for r in srv.get("ramp", [])})
    if all_targets:
        ax2.plot(all_targets, all_targets, linestyle="--", color="#71717a", linewidth=1.2, label="Ideal 1:1")

    ax1.set_title("Latency vs Target RPS (solid=p99, dotted=p50)", fontweight="bold")
    ax1.set_xlabel("Target RPS")
    ax1.set_ylabel("Latency (ms)")
    ax1.set_xscale("log")
    ax1.legend(fontsize=8)

    ax2.set_title("Achieved QPS vs Target RPS (Saturation)", fontweight="bold")
    ax2.set_xlabel("Target RPS")
    ax2.set_ylabel("Achieved QPS")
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

    ax1.set_title("Transport Comparison: Throughput (QPS) & p95 Latency", fontweight="bold")
    ax1.set_ylabel("QPS")
    ax1.legend(ncol=min(3, len(names)), fontsize=8)

    ax2.set_ylabel("p95 Latency (ms)")
    ax2.set_xticks(x)
    ax2.set_xticklabels([p.upper() for p in protos])

    fig.tight_layout()
    fig.savefig(out_dir / "03_transports_comparison.png")
    plt.close(fig)


def plot_resources(servers: dict[str, Any], out_dir: Path) -> None:
    names = list(servers.keys())
    labels = [servers[s]["display_name"] for s in names]
    idle_mem = [servers[s].get("idle_rss_mb", 0) for s in names]
    peak_mem = [servers[s]["hot"].get("peak_rss_mb", 0) for s in names]
    cpu_hot = [servers[s]["hot"].get("avg_cpu_pct", 0) for s in names]

    x = np.arange(len(names))
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(12.5, 5))

    w = 0.35
    ax1.bar(x - w / 2, idle_mem, w, label="Idle (Blocklist Loaded)", color="#64748b")
    ax1.bar(x + w / 2, peak_mem, w, label="Peak Under Hot Load", color="#f59e0b")
    ax1.set_title("Memory Footprint (RSS MB)", fontweight="bold")
    ax1.set_ylabel("Memory (MB)")
    ax1.set_xticks(x)
    ax1.set_xticklabels(labels, rotation=15)
    ax1.legend()

    colors = [PALETTE.get(k, "#68b67b") for k in names]
    bars = ax2.bar(x, cpu_hot, color=colors, width=0.5)
    for b in bars:
        h = b.get_height()
        ax2.annotate(f"{h:.0f}%", xy=(b.get_x() + b.get_width() / 2, h), xytext=(0, 3), textcoords="offset points", ha="center", fontsize=8)
    ax2.set_title("CPU Utilization Under Hot Load (% across pinned cores)", fontweight="bold")
    ax2.set_ylabel("CPU %")
    ax2.set_xticks(x)
    ax2.set_xticklabels(labels, rotation=15)

    fig.tight_layout()
    fig.savefig(out_dir / "04_memory_and_cpu.png")
    plt.close(fig)


def plot_hot_percentiles(servers: dict[str, Any], out_dir: Path) -> None:
    names = list(servers.keys())
    pct_keys = [("p50_ms", "p50"), ("p90_ms", "p90"), ("p95_ms", "p95"), ("p99_ms", "p99")]
    x = np.arange(len(pct_keys))
    width = 0.8 / max(1, len(names))

    fig, ax = plt.subplots(figsize=(11, 5.2))
    for idx, key in enumerate(names):
        srv = servers[key]
        vals = [srv["hot"].get(pk, 0) for pk, _ in pct_keys]
        offset = (idx - (len(names) - 1) / 2.0) * width
        ax.bar(x + offset, vals, width, label=srv["display_name"], color=PALETTE.get(key, "#a1a1aa"))

    ax.set_title("Hot Cache Latency Percentiles (UDP)", fontweight="bold")
    ax.set_ylabel("Latency (ms)")
    ax.set_xticks(x)
    ax.set_xticklabels([label for _, label in pct_keys])
    ax.legend()
    fig.tight_layout()
    fig.savefig(out_dir / "05_hot_latency_percentiles.png")
    plt.close(fig)


def write_markdown_report(summary: dict[str, Any], out_dir: Path) -> None:
    meta = summary.get("meta", {})
    servers = summary.get("servers", {})

    lines = [
        "# DNS Benchmark Report",
        "",
        f"- **Mode**: `{meta.get('mode')}` | **Repeats**: `{meta.get('repeats')}` | **Cooldown**: `{meta.get('cooldown_secs')}s`",
        f"- **CPU Pinning**: server `{meta.get('server_cpus')}`, generator+mock `{meta.get('load_cpus')}` | **Upstream delay**: `{meta.get('upstream_delay_ms')}ms`",
        "",
        "## Cold vs Hot Cache (UDP)",
        "",
        "| Server | Cold QPS (mean ± σ) | Cold p95 (ms) | Hot QPS (mean ± σ) | Hot p50 (ms) | Hot p99 (ms) | Idle RAM (MB) | Peak RAM (MB) |",
        "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
    ]

    for key, srv in servers.items():
        cold = srv.get("cold", {})
        hot = srv.get("hot", {})
        lines.append(
            f"| {srv['display_name']} "
            f"| {cold.get('qps', 0):,.0f} ± {cold.get('qps_std', 0):,.0f} "
            f"| {cold.get('p95_ms', 0):.2f} "
            f"| {hot.get('qps', 0):,.0f} ± {hot.get('qps_std', 0):,.0f} "
            f"| {hot.get('p50_ms', 0):.2f} "
            f"| {hot.get('p99_ms', 0):.2f} "
            f"| {srv.get('idle_rss_mb', 0):.1f} "
            f"| {hot.get('peak_rss_mb', 0):.1f} |"
        )

    lines.extend(["", "## Transport Comparison (Hot Zipf QPS / p95 ms)", ""])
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
    if not servers:
        print("No server results found in summary.json")
        return

    setup_theme()
    plot_cold_vs_hot(servers, results_dir)
    plot_ramp(servers, results_dir)
    plot_transports(servers, results_dir)
    plot_resources(servers, results_dir)
    plot_hot_percentiles(servers, results_dir)
    write_markdown_report(summary, results_dir)
    print(f"Generated 5 charts + REPORT.md in {results_dir}")


if __name__ == "__main__":
    main()
