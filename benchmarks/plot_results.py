#!/usr/bin/env python3
"""Генерация графиков в светлой (белой) теме, Markdown-сводки и PDF-отчёта (REPORT.pdf) на русском языке."""

from __future__ import annotations

import argparse
import json
from pathlib import Path
from typing import Any

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np
import seaborn as sns

PALETTE = {
    "mendako": "#16A34A",     # Изумрудный
    "adguard": "#2563EB",     # Синий
    "technitium": "#7C3AED",  # Фиолетовый
    "pihole": "#DC2626",      # Красный
    "coredns": "#D97706",     # Янтарный
    "unbound": "#0D9488",     # Бирюзовый
}

TRANSPORT_ORDER = ["udp", "tcp", "dot", "doh", "doq"]
TRANSPORT_LABELS = {
    "udp": "UDP",
    "tcp": "TCP",
    "dot": "DoT",
    "doh": "DoH",
    "doq": "DoQ",
}


def setup_theme() -> None:
    sns.set_theme(style="whitegrid", context="notebook")
    plt.rcParams.update(
        {
            "font.family": "DejaVu Sans",
            "figure.facecolor": "#FFFFFF",
            "axes.facecolor": "#FFFFFF",
            "axes.edgecolor": "#CBD5E1",
            "axes.linewidth": 0.9,
            "axes.spines.top": False,
            "axes.spines.right": False,
            "axes.labelcolor": "#1E293B",
            "axes.titlecolor": "#0F172A",
            "text.color": "#0F172A",
            "xtick.color": "#334155",
            "ytick.color": "#334155",
            "grid.color": "#E2E8F0",
            "grid.linestyle": "--",
            "grid.linewidth": 0.75,
            "legend.facecolor": "#F8FAFC",
            "legend.edgecolor": "#CBD5E1",
            "legend.framealpha": 0.95,
            "savefig.facecolor": "#FFFFFF",
            "savefig.dpi": 200,
        }
    )


def _srv_color(key: str) -> str:
    return PALETTE.get(key, "#475569")


def _fmt_int(val: float) -> str:
    return f"{val:,.0f}".replace(",", " ")


def plot_cold_vs_hot(servers: dict[str, Any], out_dir: Path) -> Path:
    names = list(servers.keys())
    labels = [servers[s]["display_name"] for s in names]
    cold_qps = [float(servers[s].get("cold", {}).get("qps", 0)) for s in names]
    cold_err = [float(servers[s].get("cold", {}).get("qps_std", 0)) for s in names]
    hot_qps = [float(servers[s].get("hot", {}).get("qps", 0)) for s in names]
    hot_err = [float(servers[s].get("hot", {}).get("qps_std", 0)) for s in names]
    hot_hits = [float(servers[s].get("hot", {}).get("cache_hit_ratio_pct", 0)) for s in names]
    hot_valid = [float(servers[s].get("hot", {}).get("valid_success_pct", 100.0)) for s in names]

    x = np.arange(len(names))
    width = 0.36

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(14.5, 5.8), gridspec_kw={"width_ratios": [1.55, 1.0]})

    bars1 = ax1.bar(
        x - width / 2, cold_qps, width, yerr=cold_err, capsize=4,
        label="Холодный кэш (Cold UDP)", color="#60A5FA", edgecolor="#1D4ED8", linewidth=0.7, alpha=0.92,
    )
    bars2 = ax1.bar(
        x + width / 2, hot_qps, width, yerr=hot_err, capsize=4,
        label="Горячий кэш (Hot Zipf UDP)", color="#22C55E", edgecolor="#15803D", linewidth=0.7, alpha=0.92,
    )

    max_y = max(hot_qps + cold_qps + [1.0])
    ax1.set_ylim(0, max_y * 1.24)

    for i, b in enumerate(bars1):
        h = b.get_height()
        if h > 0:
            ax1.annotate(
                _fmt_int(h),
                xy=(b.get_x() + b.get_width() / 2, h + cold_err[i]),
                xytext=(0, 4), textcoords="offset points",
                ha="center", va="bottom", fontsize=8, color="#1E3A8A", fontweight="bold",
            )

    for i, b in enumerate(bars2):
        h = b.get_height()
        speedup = (hot_qps[i] / cold_qps[i]) if cold_qps[i] > 0 else 0.0
        if h > 0:
            ax1.annotate(
                f"{_fmt_int(h)}\n(×{speedup:.1f})",
                xy=(b.get_x() + b.get_width() / 2, h + hot_err[i]),
                xytext=(0, 4), textcoords="offset points",
                ha="center", va="bottom", fontsize=8, color="#14532D", fontweight="bold",
            )

    ax1.set_title("Пропускная способность: Холодный vs Горячий кэш (среднее ± σ)", pad=10, fontweight="bold")
    ax1.set_ylabel("Запросов в секунду (RPS)")
    ax1.set_xticks(x)
    ax1.set_xticklabels(labels, rotation=15, ha="right")
    ax1.legend(loc="upper left")

    # Right panel: Cache hit % + Valid answer %
    y_pos = np.arange(len(names))
    h_bar = 0.34
    ax2.barh(y_pos - h_bar / 2, hot_hits, h_bar, label="Попадания в кэш (Hot Hit %)", color="#0EA5E9", edgecolor="#0369A1", linewidth=0.7)
    ax2.barh(y_pos + h_bar / 2, hot_valid, h_bar, label="Успешные ответы (Valid %)", color="#10B981", edgecolor="#047857", linewidth=0.7)
    ax2.set_xlim(0, 118)
    ax2.set_yticks(y_pos)
    ax2.set_yticklabels(labels)
    ax2.invert_yaxis()
    ax2.set_xlabel("Доля (%)")
    ax2.set_title("Эффективность кэша и доля валидных ответов", pad=10, fontweight="bold")
    for idx in range(len(names)):
        ax2.text(hot_hits[idx] + 1.5, idx - h_bar / 2, f"{hot_hits[idx]:.1f}%", va="center", fontsize=8, color="#0369A1")
        ax2.text(hot_valid[idx] + 1.5, idx + h_bar / 2, f"{hot_valid[idx]:.1f}%", va="center", fontsize=8, color="#047857")
    ax2.legend(loc="lower left", fontsize=8.5)

    fig.tight_layout()
    out = out_dir / "01_cold_vs_hot_qps.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_ramp(servers: dict[str, Any], out_dir: Path) -> Path:
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(14.5, 5.8))

    any_ramp = False
    for key, srv in servers.items():
        ramp = srv.get("ramp", [])
        if not ramp:
            continue
        any_ramp = True
        rps = [float(step.get("qps", 0)) for step in ramp]
        target_rps = [float(step.get("target_rps", 0)) for step in ramp]
        p50 = [max(0.01, float(step.get("p50_ms", 0))) for step in ramp]
        p99 = [max(0.01, float(step.get("p99_ms", 0))) for step in ramp]
        jitter_ratio = [max(1.0, p9 / max(0.05, p5)) for p5, p9 in zip(p50, p99)]

        color = _srv_color(key)
        ax1.plot(rps, p99, marker="o", linewidth=2.3, markersize=6, color=color, label=f"{srv['display_name']} (p99)")
        ax1.plot(rps, p50, linestyle="--", marker=".", linewidth=1.3, alpha=0.65, color=color)

        ax2.plot(target_rps, jitter_ratio, marker="s", linewidth=2.2, markersize=5.5, color=color, label=srv["display_name"])

    if any_ramp:
        ax1.set_yscale("log")
        ax1.set_title("Кривые насыщения: Задержка (p99 сплошная / p50 пунктир) vs RPS", pad=10, fontweight="bold")
        ax1.set_xlabel("Достигнутая пропускная способность (RPS)")
        ax1.set_ylabel("Задержка, мс (лог. шкала)")
        ax1.legend(loc="upper left", fontsize=8.5)

        ax2.set_yscale("log")
        ax2.set_title("Стабильность хвоста задержек (индекс джиттера p99 / p50)", pad=10, fontweight="bold")
        ax2.set_xlabel("Целевая нагрузка (RPS)")
        ax2.set_ylabel("Коэффициент p99 / p50 (лог. шкала)")
        ax2.legend(loc="upper left", fontsize=8.5)
    else:
        ax1.text(0.5, 0.5, "Нет данных ступенчатой нагрузки", ha="center", va="center", transform=ax1.transAxes)
        ax2.text(0.5, 0.5, "Нет данных ступенчатой нагрузки", ha="center", va="center", transform=ax2.transAxes)

    fig.tight_layout()
    out = out_dir / "02_ramp_latency_vs_rps.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_transports(servers: dict[str, Any], out_dir: Path) -> Path:
    names = list(servers.keys())
    labels = [servers[s]["display_name"] for s in names]
    present = [p for p in TRANSPORT_ORDER if any(p in servers[s].get("transports", {}) for s in names)]
    if not present:
        present = TRANSPORT_ORDER

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(15.0, 5.8), gridspec_kw={"width_ratios": [1.15, 1.25]})

    # Left: Normalized heatmap of RPS + exact RPS / p50 label inside each cell
    mat_norm = np.zeros((len(names), len(present)))
    annot = np.empty((len(names), len(present)), dtype=object)

    for j, proto in enumerate(present):
        col_vals = [float(servers[s].get("transports", {}).get(proto, {}).get("qps", 0.0)) for s in names]
        col_max = max(col_vals) if max(col_vals) > 0 else 1.0
        for i, s in enumerate(names):
            tr = servers[s].get("transports", {}).get(proto)
            if tr and tr.get("qps", 0) > 0:
                qps = float(tr["qps"])
                p99_ms = float(tr.get("p99_ms", 0))
                mat_norm[i, j] = (qps / col_max) * 100.0
                annot[i, j] = f"{_fmt_int(qps)}\n(p99: {p99_ms:.1f} мс)"
            else:
                mat_norm[i, j] = np.nan
                annot[i, j] = "—"

    mask = np.isnan(mat_norm)
    cmap = sns.color_palette("YlGn", as_cmap=True)
    cmap.set_bad("#F1F5F9")
    sns.heatmap(
        mat_norm,
        mask=mask,
        annot=annot,
        fmt="",
        cmap=cmap,
        vmin=0,
        vmax=100,
        linewidths=1.0,
        linecolor="#FFFFFF",
        cbar_kws={"label": "Относительно лидера в транспорте (%)"},
        ax=ax1,
        annot_kws={"fontsize": 8.5, "fontweight": "bold"},
    )
    ax1.set_xticklabels([TRANSPORT_LABELS[p] for p in present], fontweight="bold")
    ax1.set_yticklabels(labels, rotation=0)
    ax1.set_title("Тепловая карта транспортов: RPS и задержка p99", pad=10, fontweight="bold")

    # Right: Grouped log-scale bar comparison
    x = np.arange(len(present))
    n = len(names)
    width = 0.78 / max(1, n)
    for i, key in enumerate(names):
        vals = []
        for proto in present:
            tr = servers[key].get("transports", {}).get(proto, {})
            vals.append(max(0.0, float(tr.get("qps", 0.0))))
        offset = (i - (n - 1) / 2) * width
        bars = ax2.bar(
            x + offset, vals, width * 0.92,
            label=servers[key]["display_name"], color=_srv_color(key), edgecolor="#FFFFFF", linewidth=0.5, alpha=0.92,
        )
        for b in bars:
            h = b.get_height()
            if h > 0:
                lbl = f"{h/1000:.1f}k" if h >= 1000 else f"{h:.0f}"
                ax2.annotate(
                    lbl,
                    xy=(b.get_x() + b.get_width() / 2, h),
                    xytext=(0, 3), textcoords="offset points",
                    ha="center", va="bottom", fontsize=6.5, color="#334155", rotation=75,
                )

    ax2.set_yscale("log")
    ax2.set_ylim(100, max(1000, max(
        (float(servers[s].get("transports", {}).get(p, {}).get("qps", 1)) for s in names for p in present),
        default=100000,
    ) * 3.0))
    ax2.set_xticks(x)
    ax2.set_xticklabels([TRANSPORT_LABELS[p] for p in present], fontweight="bold")
    ax2.set_ylabel("Запросов в секунду (RPS, лог. шкала)")
    ax2.set_title("Сравнение пропускной способности по протоколам", pad=10, fontweight="bold")
    ax2.legend(loc="upper right", ncol=2, fontsize=8)

    fig.tight_layout()
    out = out_dir / "03_transports_comparison.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_detailed_percentiles(servers: dict[str, Any], out_dir: Path) -> Path:
    pct_keys = ["p10_ms", "p25_ms", "p50_ms", "p75_ms", "p90_ms", "p95_ms", "p99_ms", "p999_ms"]
    pct_labels = ["p10", "p25", "p50", "p75", "p90", "p95", "p99", "p99.9"]
    xs = np.arange(len(pct_keys))

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(14.5, 5.8))

    # Left: Percentile profile curve (Hot Cache) + shaded min-max band? Curve across percentiles
    for key, srv in servers.items():
        hot = srv.get("hot", {})
        if not hot:
            continue
        vals = [max(0.01, float(hot.get(pk, 0))) for pk in pct_keys]
        ax1.plot(xs, vals, marker="o", linewidth=2.2, markersize=5, label=srv["display_name"], color=_srv_color(key))

    ax1.set_yscale("log")
    ax1.set_xticks(xs)
    ax1.set_xticklabels(pct_labels)
    ax1.set_ylabel("Задержка, мс (лог. шкала)")
    ax1.set_xlabel("Процентиль распределения")
    ax1.set_title("Профиль задержек p10 → p99.9 (Горячий кэш UDP)", pad=10, fontweight="bold")
    ax1.legend(loc="upper left", fontsize=8.5)

    # Right: Box/whisker range chart [min .. p25 .. p50 .. p75 .. p99] + mean diamond (Hot Cache)
    names = list(servers.keys())
    y_pos = np.arange(len(names))
    for i, key in enumerate(names):
        hot = servers[key].get("hot", {})
        if not hot:
            continue
        c = _srv_color(key)
        vmin = max(0.01, float(hot.get("min_ms", 0.05)))
        p25 = max(0.01, float(hot.get("p25_ms", 0.1)))
        p50 = max(0.01, float(hot.get("p50_ms", 0.2)))
        p75 = max(0.01, float(hot.get("p75_ms", 0.3)))
        p99 = max(0.01, float(hot.get("p99_ms", 1.0)))
        mean = max(0.01, float(hot.get("mean_ms", p50)))

        # Whisker min..p99
        ax2.plot([vmin, p99], [i, i], color=c, linewidth=2.0, alpha=0.65)
        ax2.plot([vmin, vmin], [i - 0.15, i + 0.15], color=c, linewidth=1.8, alpha=0.8)
        ax2.plot([p99, p99], [i - 0.15, i + 0.15], color=c, linewidth=1.8, alpha=0.8)
        # IQR bar p25..p75
        ax2.barh(i, p75 - p25, left=p25, height=0.42, color=c, alpha=0.35, edgecolor=c, linewidth=1.5)
        # Median line
        ax2.plot([p50, p50], [i - 0.21, i + 0.21], color="#0F172A", linewidth=2.5, zorder=5)
        # Mean diamond
        ax2.scatter([mean], [i], marker="D", s=38, color="#FFFFFF", edgecolor="#0F172A", linewidth=1.2, zorder=6)
        ax2.text(p99 * 1.12, i, f"p50={p50:.2f} / p99={p99:.2f} мс", va="center", fontsize=8, color="#334155")

    ax2.set_xscale("log")
    max_p99 = max((float(servers[k].get("hot", {}).get("p99_ms", 1.0)) for k in names), default=10.0)
    ax2.set_xlim(0.02, max(10.0, max_p99 * 6.0))
    ax2.set_yticks(y_pos)
    ax2.set_yticklabels([servers[k]["display_name"] for k in names])
    ax2.invert_yaxis()
    ax2.set_xlabel("Задержка, мс (лог. шкала) — интервал [min | p25..p75 | p99], медиана ▌, среднее ◇")
    ax2.set_title("Размах и межквартильный диапазон задержек (Hot UDP)", pad=10, fontweight="bold")

    fig.tight_layout()
    out = out_dir / "04_latency_percentiles_detailed.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_memory_and_cpu_over_time(servers: dict[str, Any], out_dir: Path) -> Path:
    """Динамика потребления памяти (RSS) и загрузки CPU во времени."""
    names = list(servers.keys())

    # Check if high-res per-second timelines exist in hot or cold
    has_hires = any(
        isinstance(servers[s].get("hot", {}).get("rss_timeline"), list)
        and len(servers[s].get("hot", {}).get("rss_timeline", [])) >= 3
        for s in names
    )

    fig, (ax1, ax2) = plt.subplots(2, 1, figsize=(13.5, 8.6), sharex=has_hires)

    if has_hires:
        max_load_t = 0.0
        for key in names:
            srv = servers[key]
            c = _srv_color(key)
            hot = srv.get("hot", {})
            rss_tl = hot.get("rss_timeline") or []
            cpu_tl = hot.get("cpu_timeline") or []
            load_dur = float(hot.get("load_duration_s", 0.0))
            if load_dur > max_load_t:
                max_load_t = load_dur

            if rss_tl:
                ts = np.array([p[0] for p in rss_tl], dtype=float)
                mean_r = np.array([p[1] for p in rss_tl], dtype=float)
                std_r = np.array([p[2] if len(p) > 2 else 0.0 for p in rss_tl], dtype=float)
                ax1.plot(ts, mean_r, linewidth=2.3, color=c, label=srv["display_name"])
                if np.any(std_r > 0):
                    ax1.fill_between(ts, np.maximum(0, mean_r - std_r), mean_r + std_r, color=c, alpha=0.14)

            if cpu_tl:
                ts_c = np.array([p[0] for p in cpu_tl], dtype=float)
                mean_c = np.array([p[1] for p in cpu_tl], dtype=float)
                std_c = np.array([p[2] if len(p) > 2 else 0.0 for p in cpu_tl], dtype=float)
                ax2.plot(ts_c, mean_c, linewidth=2.2, color=c, label=srv["display_name"])
                if np.any(std_c > 0):
                    ax2.fill_between(ts_c, np.maximum(0, mean_c - std_c), mean_c + std_c, color=c, alpha=0.14)

        if max_load_t > 0:
            for ax in (ax1, ax2):
                ax.axvline(max_load_t, color="#475569", linestyle=":", linewidth=1.4)
            y0, y1 = ax1.get_ylim()
            ax1.annotate(
                "↓ Спад нагрузки / очистка памяти",
                xy=(max_load_t, y0 + 0.14 * (y1 - y0)),
                xytext=(8, 0), textcoords="offset points",
                fontsize=8.5, color="#334155", fontweight="bold",
                bbox={"boxstyle": "round,pad=0.25", "facecolor": "#F8FAFC", "edgecolor": "#CBD5E1"},
            )

        ax1.set_title("Динамика потребления физической памяти (RSS) во времени (Hot Cache + Settle)", pad=28, fontweight="bold")
        ax1.set_ylabel("Память процесса RSS (МБ)")
        ax1.legend(bbox_to_anchor=(0.5, 1.01), loc="lower center", ncol=6, fontsize=8.5)

        ax2.set_title("Динамика загрузки процессора (CPU) во времени", pad=28, fontweight="bold")
        ax2.set_ylabel("Суммарная загрузка CPU (%)")
        ax2.set_xlabel("Время от старта теста (сек)")
        ax2.legend(bbox_to_anchor=(0.5, 1.01), loc="lower center", ncol=6, fontsize=8.5)
    else:
        # Graceful chronological lifecycle fallback across all benchmark stages (works with existing summary.json)
        max_ramp = max((len(servers[s].get("ramp", [])) for s in names), default=0)
        present_tr = [p for p in TRANSPORT_ORDER if any(p in servers[s].get("transports", {}) for s in names)]

        stage_labels = ["Простой", "Cold UDP", "Hot UDP"]
        stage_labels += [f"Ramp #{i+1}" for i in range(max_ramp)]
        stage_labels += [TRANSPORT_LABELS[p] for p in present_tr]
        stage_labels.append("Охлаждение")

        xs = np.arange(len(stage_labels))
        for key in names:
            srv = servers[key]
            c = _srv_color(key)
            idle = float(srv.get("idle_rss_mb", 0.0))
            cold = srv.get("cold", {})
            hot = srv.get("hot", {})
            ramp = srv.get("ramp", [])
            tr = srv.get("transports", {})

            rss_pts: list[float] = [
                idle,
                float(cold.get("avg_rss_mb", idle)),
                float(hot.get("avg_rss_mb", idle)),
            ]
            cpu_pts: list[float] = [
                0.0,
                float(cold.get("avg_cpu_pct", 0.0)),
                float(hot.get("avg_cpu_pct", 0.0)),
            ]
            for i in range(max_ramp):
                if i < len(ramp):
                    rss_pts.append(float(ramp[i].get("avg_rss_mb", np.nan)))
                    cpu_pts.append(float(ramp[i].get("avg_cpu_pct", np.nan)))
                else:
                    rss_pts.append(np.nan)
                    cpu_pts.append(np.nan)
            for proto in present_tr:
                if proto in tr:
                    rss_pts.append(float(tr[proto].get("avg_rss_mb", np.nan)))
                    cpu_pts.append(float(tr[proto].get("avg_cpu_pct", np.nan)))
                else:
                    rss_pts.append(np.nan)
                    cpu_pts.append(np.nan)
            rss_pts.append(float(hot.get("settled_rss_mb", np.nan)))
            cpu_pts.append(0.0)

            ax1.plot(xs, rss_pts, marker="o", linewidth=2.2, markersize=5, color=c, label=srv["display_name"])
            ax2.plot(xs, cpu_pts, marker="o", linewidth=2.2, markersize=5, color=c, label=srv["display_name"])

        ax1.set_xticks(xs)
        ax1.set_xticklabels(stage_labels, rotation=22, ha="right", fontsize=8.5)
        ax1.set_ylabel("Память процесса RSS (МБ)")
        ax1.set_title("Эволюция потребления памяти (RSS) по этапам прогона", pad=28, fontweight="bold")
        ax1.legend(bbox_to_anchor=(0.5, 1.01), loc="lower center", ncol=6, fontsize=8.5)

        ax2.set_xticks(xs)
        ax2.set_xticklabels(stage_labels, rotation=22, ha="right", fontsize=8.5)
        ax2.set_ylabel("Средняя загрузка CPU (%)")
        ax2.set_xlabel("Хронологические этапы тестирования")
        ax2.set_title("Эволюция загрузки CPU по этапам прогона", pad=28, fontweight="bold")
        ax2.legend(bbox_to_anchor=(0.5, 1.01), loc="lower center", ncol=6, fontsize=8.5)

    fig.tight_layout()
    out = out_dir / "05_memory_and_cpu_over_time.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_cpu_per_core_and_split(servers: dict[str, Any], meta: dict[str, Any], out_dir: Path) -> Path:
    names = list(servers.keys())
    labels = [servers[s]["display_name"] for s in names]

    all_cores: set[str] = set()
    for s in names:
        all_cores.update((servers[s].get("hot", {}).get("per_core_cpu_pct") or {}).keys())
    core_list = sorted(all_cores, key=lambda x: int(x)) if all_cores else ["0"]

    fig, (ax1, ax2, ax3) = plt.subplots(1, 3, figsize=(16.5, 5.5))

    # 1. Per-core bars
    x = np.arange(len(names))
    w = 0.72 / max(1, len(core_list))
    core_colors = ["#2563EB", "#0EA5E9", "#0D9488", "#8B5CF6", "#D97706", "#DC2626"]
    for idx, cid in enumerate(core_list):
        vals = [float(servers[s].get("hot", {}).get("per_core_cpu_pct", {}).get(cid, 0)) for s in names]
        offset = (idx - (len(core_list) - 1) / 2) * w
        ax1.bar(x + offset, vals, w * 0.92, label=f"Ядро {cid}", color=core_colors[idx % len(core_colors)], alpha=0.9)
    ax1.set_xticks(x)
    ax1.set_xticklabels(labels, rotation=18, ha="right")
    ax1.set_ylabel("Загрузка ядра (%)")
    ax1.set_ylim(0, 112)
    ax1.set_title(f"Загрузка по ядрам CPU ({meta.get('server_cpus', '?')})", pad=10, fontweight="bold")
    ax1.legend(loc="upper right", fontsize=8)

    # 2. User vs Kernel space
    user_vals = [float(servers[s].get("hot", {}).get("cpu_user_pct", 0)) for s in names]
    sys_vals = [float(servers[s].get("hot", {}).get("cpu_sys_pct", 0)) for s in names]
    ax2.bar(x, user_vals, 0.56, label="User space (код сервера)", color="#3B82F6", alpha=0.9)
    ax2.bar(x, sys_vals, 0.56, bottom=user_vals, label="Kernel space (сокеты / ядро)", color="#F97316", alpha=0.9)
    for i in range(len(names)):
        tot = user_vals[i] + sys_vals[i]
        if tot > 0:
            ax2.text(i, tot + 2.5, f"{tot:.0f}%", ha="center", va="bottom", fontsize=8, fontweight="bold", color="#1E293B")
    ax2.set_xticks(x)
    ax2.set_xticklabels(labels, rotation=18, ha="right")
    ax2.set_ylim(0, max((u + s for u, s in zip(user_vals, sys_vals)), default=100.0) * 1.25)
    ax2.set_ylabel("Процессорное время (%)")
    ax2.set_title("User vs Kernel Space (Hot UDP)", pad=10, fontweight="bold")
    ax2.legend(loc="upper right", fontsize=8)

    # 3. Context switches vs OS threads scatter (size proportional to RPS)
    label_offsets = {
        "unbound": (10, -4),
        "coredns": (8, 12),
        "adguard": (-10, -18),
        "pihole": (8, -6),
        "mendako": (6, 8),
        "technitium": (-45, 10),
    }
    max_thr = 0.0
    for s in names:
        h = servers[s].get("hot", {})
        threads = float(h.get("max_threads", 1))
        ctx_s = float(h.get("vol_ctx_per_s", 0)) + float(h.get("nonvol_ctx_per_s", 0))
        qps = max(1000.0, float(h.get("qps", 1000.0)))
        max_thr = max(max_thr, threads)
        c = _srv_color(s)
        ax3.scatter(
            [threads], [ctx_s], s=max(90, qps / 160.0),
            color=c, alpha=0.82, edgecolor="#0F172A", linewidth=1.2,
        )
        dx, dy = label_offsets.get(s, (6, 4))
        ax3.annotate(
            f"{servers[s]['display_name']}\n({_fmt_int(qps)} rps)",
            xy=(threads, ctx_s), xytext=(dx, dy), textcoords="offset points",
            fontsize=7.6, color="#1E293B",
        )
    ax3.set_yscale("symlog", linthresh=300)
    ax3.set_xlim(0, max(20.0, max_thr * 1.18))
    _, cur_y_top = ax3.get_ylim()
    ax3.set_ylim(-50, max(2000.0, cur_y_top * 2.2))
    ax3.set_xlabel("Максимум потоков ОС (Threads)")
    ax3.set_ylabel("Переключения контекста / сек (symlog)")
    ax3.set_title("Цена конкурентности (размер = RPS)", pad=10, fontweight="bold")

    fig.tight_layout()
    out = out_dir / "06_cpu_per_core_and_split.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_memory_alloc_and_cleanup(servers: dict[str, Any], out_dir: Path) -> Path:
    names = list(servers.keys())
    labels = [servers[s]["display_name"] for s in names]

    idle_rss = [float(servers[s].get("idle_rss_mb", 0)) for s in names]
    peak_rss = [float(servers[s].get("hot", {}).get("peak_rss_mb", 0)) for s in names]
    settled_rss = [float(servers[s].get("hot", {}).get("settled_rss_mb", 0)) for s in names]
    alloc_rate = [float(servers[s].get("hot", {}).get("rss_alloc_rate_mb_s", 0)) for s in names]
    cleanup_rate = [float(servers[s].get("hot", {}).get("rss_cleanup_rate_mb_s", 0)) for s in names]
    minflt = [float(servers[s].get("hot", {}).get("minflt_per_s", 0)) for s in names]

    fig, (ax1, ax2, ax3) = plt.subplots(1, 3, figsize=(16.5, 5.5))

    # 1. Dumbbell trajectory: Idle -> Peak -> Settled
    y = np.arange(len(names))
    for i in range(len(names)):
        lo = min(idle_rss[i], peak_rss[i], settled_rss[i])
        hi = max(idle_rss[i], peak_rss[i], settled_rss[i])
        ax1.plot([lo, hi], [i, i], color="#94A3B8", linewidth=2.2, zorder=1)
    ax1.scatter(idle_rss, y, s=70, color="#64748B", label="Простой (Idle)", zorder=3)
    ax1.scatter(peak_rss, y, s=90, marker="^", color="#DC2626", label="Пик под нагрузкой", zorder=4)
    ax1.scatter(settled_rss, y, s=75, marker="s", color="#16A34A", label="После спада (Settled)", zorder=5)
    for i in range(len(names)):
        recl = max(0.0, peak_rss[i] - settled_rss[i])
        ax1.text(peak_rss[i] + 3, i, f"{peak_rss[i]:.0f} МБ (-{recl:.1f})", va="center", fontsize=8, color="#334155")
    ax1.set_yticks(y)
    ax1.set_yticklabels(labels)
    ax1.invert_yaxis()
    ax1.set_xlim(0, max(peak_rss + [50.0]) * 1.28)
    ax1.set_xlabel("Физическая память RSS (МБ)")
    ax1.set_title("Жизненный цикл RSS памяти", pad=10, fontweight="bold")
    ax1.legend(loc="lower right", fontsize=8)

    # 2. RSS Alloc vs Cleanup rates
    x = np.arange(len(names))
    w = 0.36
    ax2.bar(x - w / 2, alloc_rate, w, label="Рост RSS (+МБ/с)", color="#EF4444", alpha=0.88)
    ax2.bar(x + w / 2, cleanup_rate, w, label="Очистка RSS (-МБ/с)", color="#10B981", alpha=0.88)
    ax2.set_xticks(x)
    ax2.set_xticklabels(labels, rotation=18, ha="right")
    ax2.set_ylabel("Скорость изменения (МБ/с)")
    ax2.set_title("Интенсивность роста vs очистки RSS", pad=10, fontweight="bold")
    ax2.legend(loc="upper right", fontsize=8)

    # 3. Minor Page Faults / s
    bars3 = ax3.bar(x, minflt, 0.56, color=[_srv_color(s) for s in names], alpha=0.9)
    for b in bars3:
        h = b.get_height()
        ax3.annotate(f"{h:,.0f}", xy=(b.get_x() + b.get_width() / 2, h), xytext=(0, 3), textcoords="offset points", ha="center", fontsize=8)
    ax3.set_xticks(x)
    ax3.set_xticklabels(labels, rotation=18, ha="right")
    ax3.set_ylabel("Страничных ошибок / сек")
    ax3.set_title("Частота Minor Page Faults (ОС)", pad=10, fontweight="bold")

    fig.tight_layout()
    out = out_dir / "07_memory_alloc_and_cleanup.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_mendako_dotnet_gc(servers: dict[str, Any], out_dir: Path) -> Path | None:
    mendako = servers.get("mendako")
    if not mendako:
        return None
    phases = []
    phase_labels = []
    for k, lbl in [("cold", "Cold UDP"), ("hot", "Hot UDP")]:
        if k in mendako and "dotnet_alloc_rate_mb_s" in mendako[k]:
            phases.append(mendako[k])
            phase_labels.append(lbl)
    for proto in TRANSPORT_ORDER:
        tr = mendako.get("transports", {}).get(proto, {})
        if "dotnet_alloc_rate_mb_s" in tr:
            phases.append(tr)
            phase_labels.append(TRANSPORT_LABELS[proto])
    if not phases:
        return None

    alloc = [float(p.get("dotnet_alloc_rate_mb_s", 0)) for p in phases]
    cleanup = [float(p.get("dotnet_gc_cleanup_rate_mb_s", 0)) for p in phases]
    heap = [float(p.get("dotnet_gc_heap_mb", 0)) for p in phases]
    loh = [float(p.get("dotnet_loh_mb", 0)) for p in phases]
    gen0 = [float(p.get("dotnet_gen0_gc_per_s", 0)) for p in phases]
    gen1 = [float(p.get("dotnet_gen1_gc_per_s", 0)) for p in phases]
    gen2 = [float(p.get("dotnet_gen2_gc_per_s", 0)) for p in phases]
    gc_pct = [float(p.get("dotnet_time_in_gc_pct", 0)) for p in phases]

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(14.5, 5.5))
    x = np.arange(len(phases))
    w = 0.36

    b1 = ax1.bar(x - w / 2, alloc, w, label="Аллокация .NET (МБ/с)", color="#F59E0B", alpha=0.92)
    b2 = ax1.bar(x + w / 2, cleanup, w, label="Очистка GC (МБ/с)", color="#16A34A", alpha=0.92)
    for i, b in enumerate(b1):
        h = b.get_height()
        ax1.annotate(f"{h:.1f}\n(GC {gc_pct[i]:.1f}%)", xy=(b.get_x() + b.get_width() / 2, h), xytext=(0, 3), textcoords="offset points", ha="center", fontsize=7.5)
    for b in b2:
        h = b.get_height()
        ax1.annotate(f"{h:.1f}", xy=(b.get_x() + b.get_width() / 2, h), xytext=(0, 3), textcoords="offset points", ha="center", fontsize=7.5)
    ax1.set_xticks(x)
    ax1.set_xticklabels(phase_labels)
    ax1.set_ylim(0, max(alloc + cleanup + [1.0]) * 1.25)
    ax1.set_ylabel("Скорость (МБ/с)")
    ax1.set_title("Mendako .NET: Скорость аллокаций vs Очистка GC", pad=10, fontweight="bold")
    ax1.legend(loc="upper right", fontsize=8.5)

    ax2.bar(x - w / 2, heap, w, label="GC Куча (Heap МБ)", color="#2563EB", alpha=0.88)
    ax2.bar(x + w / 2, loh, w, label="Большие объекты (LOH МБ)", color="#8B5CF6", alpha=0.88)
    ax2_r = ax2.twinx()
    ax2_r.plot(x, gen0, marker="o", color="#DC2626", linewidth=2.0, label="Gen0 / с")
    ax2_r.plot(x, gen1, marker="s", color="#D97706", linewidth=1.6, linestyle="--", label="Gen1 / с")
    ax2_r.plot(x, gen2, marker="^", color="#0F172A", linewidth=1.5, linestyle=":", label="Gen2 / с")
    ax2_r.spines["top"].set_visible(False)
    ax2_r.set_ylabel("Частота сборок GC (сборок / сек)")
    ax2.set_xticks(x)
    ax2.set_xticklabels(phase_labels)
    ax2.set_ylabel("Размер управляемой памяти (МБ)")
    ax2.set_title("Mendako .NET: Куча (Heap/LOH) и поколения GC", pad=10, fontweight="bold")

    h1, l1 = ax2.get_legend_handles_labels()
    h2, l2 = ax2_r.get_legend_handles_labels()
    ax2.legend(h1 + h2, l1 + l2, loc="upper right", fontsize=7.8)

    fig.tight_layout()
    out = out_dir / "08_mendako_dotnet_gc.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_radar_and_pareto(servers: dict[str, Any], out_dir: Path) -> Path:
    names = list(servers.keys())

    # 5 normalized axes (higher = better)
    metrics_raw = {
        "cold_qps": [max(0.0, float(servers[s].get("cold", {}).get("qps", 0))) for s in names],
        "hot_qps": [max(0.0, float(servers[s].get("hot", {}).get("qps", 0))) for s in names],
        "inv_p99": [1.0 / max(0.05, float(servers[s].get("hot", {}).get("p99_ms", 10.0))) for s in names],
        "inv_rss": [1.0 / max(1.0, float(servers[s].get("hot", {}).get("peak_rss_mb", 100.0))) for s in names],
        "rps_per_cpu": [
            float(servers[s].get("hot", {}).get("qps", 0)) / max(1.0, float(servers[s].get("hot", {}).get("avg_cpu_pct", 100.0)))
            for s in names
        ],
    }
    norm = {}
    for k, arr in metrics_raw.items():
        mx = max(arr) if max(arr) > 0 else 1.0
        norm[k] = [v / mx for v in arr]

    categories = [
        "Холодный\nRPS",
        "Горячий\nRPS",
        "Низкая p99\nзадержка",
        "Экономия\nпамяти",
        "Эффективность\nCPU",
    ]
    n_cats = len(categories)
    angles = np.linspace(0, 2 * np.pi, n_cats, endpoint=False).tolist()
    angles += angles[:1]

    fig = plt.figure(figsize=(15.0, 6.2))
    ax1 = fig.add_subplot(121, polar=True)
    ax1.set_facecolor("#FFFFFF")
    for idx, key in enumerate(names):
        vals = [
            norm["cold_qps"][idx],
            norm["hot_qps"][idx],
            norm["inv_p99"][idx],
            norm["inv_rss"][idx],
            norm["rps_per_cpu"][idx],
        ]
        vals += vals[:1]
        c = _srv_color(key)
        ax1.plot(angles, vals, linewidth=2.2, color=c, label=servers[key]["display_name"])
        ax1.fill(angles, vals, color=c, alpha=0.08)

    ax1.set_xticks(angles[:-1])
    ax1.set_xticklabels(categories, fontsize=8.8, fontweight="bold")
    ax1.tick_params(axis="x", pad=12)
    ax1.set_ylim(0, 1.08)
    ax1.set_yticks([0.25, 0.5, 0.75, 1.0])
    ax1.set_yticklabels(["25%", "50%", "75%", "100%"], fontsize=7.5, color="#64748B")
    ax1.set_title("Интегральный профиль серверов (больше = лучше)", pad=18, fontweight="bold")
    ax1.legend(loc="upper center", bbox_to_anchor=(0.5, -0.14), ncol=3, fontsize=8)

    # Right: Pareto scatter — Peak RSS (MB) vs CPU cost per 10k req/s
    ax2 = fig.add_subplot(122)
    max_rss_val = 0.0
    max_cpu_cost = 0.0
    for key in names:
        h = servers[key].get("hot", {})
        rss = float(h.get("peak_rss_mb", 0))
        qps = max(1.0, float(h.get("qps", 0)))
        cpu = float(h.get("avg_cpu_pct", 0))
        cpu_per_10k = cpu / (qps / 10_000.0)
        max_rss_val = max(max_rss_val, rss)
        max_cpu_cost = max(max_cpu_cost, cpu_per_10k)
        c = _srv_color(key)
        ax2.scatter([rss], [cpu_per_10k], s=180, color=c, edgecolor="#0F172A", linewidth=1.2, alpha=0.88, zorder=4)
        ax2.annotate(
            f"{servers[key]['display_name']}\n({_fmt_int(qps)} rps)",
            xy=(rss, cpu_per_10k), xytext=(8, 4), textcoords="offset points", fontsize=8.5, color="#1E293B",
        )
    ax2.set_xlabel("Пиковое потребление памяти RSS (МБ) — меньше лучше ←")
    ax2.set_ylabel("Затраты CPU (%) на 10 000 RPS — меньше лучше ↓")
    ax2.set_title("Баланс Парето: Память vs Стоимость CPU под нагрузкой", pad=10, fontweight="bold")
    ax2.set_xlim(0, max(50.0, max_rss_val * 1.24))
    ax2.set_ylim(0, max(10.0, max_cpu_cost * 1.20))

    fig.tight_layout()
    out = out_dir / "09_radar_and_pareto.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def _format_host_lines(meta: dict[str, Any]) -> list[str]:
    host = meta.get("host") or {}
    if not host:
        return []
    cpu_model = str(host.get("cpu_model") or "—")
    cores = host.get("cpu_cores_total") or "?"
    ram = host.get("ram_total_gb")
    ram_str = f"{ram:.1f} ГБ RAM" if ram else "RAM —"
    os_name = str(host.get("os") or "—")
    kernel = str(host.get("kernel") or "—")
    arch = str(host.get("arch") or "—")
    dotnet = str(host.get("dotnet_version") or "").strip()
    line1 = f"Хост ({arch}): CPU {cpu_model} ({cores} vCPU), {ram_str}"
    line2 = f"ОС: {os_name} (ядро {kernel})" + (f"   |   .NET SDK/Runtime: {dotnet}" if dotnet else "")
    return [line1, line2]


def write_markdown_report(summary: dict[str, Any], out_dir: Path) -> None:
    meta = summary.get("meta", {})
    servers = summary.get("servers", {})
    host_lines = _format_host_lines(meta)
    lines = [
        "# Результаты бенчмарков DNS-серверов",
        "",
        (
            f"- **Пресет**: `{meta.get('preset', '?')}` | **Повторы**: `{meta.get('repeats', '?')}` "
            f"| **Пауза охлаждения**: `{meta.get('cooldown_secs', '?')}с` "
            f"| **Задержка апстрима**: `{meta.get('upstream_delay_ms', '?')} мс`"
        ),
        (
            f"- **Привязка ядер**: сервер `{meta.get('server_cpus', '?')}`, генератор нагрузки `{meta.get('load_cpus', '?')}` "
            f"| **Дата (UTC)**: `{meta.get('timestamp_utc', '?')}`"
        ),
    ]
    for hl in host_lines:
        lines.append(f"- **{hl.split(':', 1)[0]}**: {hl.split(':', 1)[1].strip()}")
    lines.extend([
        "",
        "## 1. Пропускная способность и надёжность (UDP, среднее ± σ)",
        "",
        "| Сервер | Cold RPS (mean ± σ) | Cold Valid % | Hot RPS (mean ± σ) | Hot Valid % | Hit % | Ускорение кэша |",
        "| --- | ---: | ---: | ---: | ---: | ---: | ---: |",
    ])
    for srv in servers.values():
        c = srv.get("cold", {})
        h = srv.get("hot", {})
        cq = float(c.get("qps", 0))
        hq = float(h.get("qps", 0))
        speedup = (hq / cq) if cq > 0 else 0.0
        lines.append(
            f"| {srv['display_name']} "
            f"| {cq:,.0f} ± {c.get('qps_std', 0):,.0f} | {c.get('valid_success_pct', 0):.1f}% "
            f"| {hq:,.0f} ± {h.get('qps_std', 0):,.0f} | {h.get('valid_success_pct', 0):.1f}% "
            f"| {h.get('cache_hit_ratio_pct', 0):.1f}% | ×{speedup:.2f} |"
        )

    lines.extend(["", "## 2. Задержки (Hot Zipf UDP, мс)", "", "| Сервер | p50 | p95 | p99 | p99.9 | Средняя ± σ | Ошибки % |", "| --- | ---: | ---: | ---: | ---: | ---: | ---: |"])
    for srv in servers.values():
        h = srv.get("hot", {})
        lines.append(
            f"| {srv['display_name']} "
            f"| {h.get('p50_ms', 0):.2f} | {h.get('p95_ms', 0):.2f} | {h.get('p99_ms', 0):.2f} | {h.get('p999_ms', 0):.2f} "
            f"| {h.get('mean_ms', 0):.2f} ± {h.get('std_ms', 0):.2f} | {h.get('error_rate_pct', 0):.2f}% |"
        )

    lines.extend([
        "",
        "## 3. Процессор, память и ОС (Hot Zipf UDP)",
        "",
        "| Сервер | Avg CPU | Peak CPU | User / Sys | RSS Простой/Ср/Пик/Спад (МБ) | Рост / Очистка (МБ/с) | MinFlt / с | Потоки |",
        "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
    ])
    for srv in servers.values():
        h = srv.get("hot", {})
        lines.append(
            f"| {srv['display_name']} "
            f"| {h.get('avg_cpu_pct', 0):.1f}% | {h.get('peak_cpu_pct', 0):.1f}% "
            f"| {h.get('cpu_user_pct', 0):.0f}% / {h.get('cpu_sys_pct', 0):.0f}% "
            f"| {srv.get('idle_rss_mb', 0):.1f} / {h.get('avg_rss_mb', 0):.1f} / {h.get('peak_rss_mb', 0):.1f} / {h.get('settled_rss_mb', 0):.1f} "
            f"| {h.get('rss_alloc_rate_mb_s', 0):.2f} / {h.get('rss_cleanup_rate_mb_s', 0):.2f} "
            f"| {h.get('minflt_per_s', 0):,.0f} | {h.get('max_threads', 0):.0f} |"
        )

    mendako = servers.get("mendako")
    if mendako and "dotnet_alloc_rate_mb_s" in mendako.get("hot", {}):
        lines.extend([
            "",
            "## 4. Телеметрия .NET GC (Mendako)",
            "",
            "| Этап | Аллокация (МБ/с) | Очистка GC (МБ/с) | GC Heap (МБ) | LOH (МБ) | Gen0/с | Gen1/с | Gen2/с | % в GC |",
            "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
        ])
        rows = [("Cold UDP", mendako.get("cold", {})), ("Hot UDP", mendako.get("hot", {}))]
        for proto in TRANSPORT_ORDER:
            if proto in mendako.get("transports", {}):
                rows.append((TRANSPORT_LABELS[proto], mendako["transports"][proto]))
        for label, d in rows:
            if "dotnet_alloc_rate_mb_s" not in d:
                continue
            lines.append(
                f"| {label} | {d.get('dotnet_alloc_rate_mb_s', 0):.2f} | {d.get('dotnet_gc_cleanup_rate_mb_s', 0):.2f} "
                f"| {d.get('dotnet_gc_heap_mb', 0):.1f} | {d.get('dotnet_loh_mb', 0):.1f} "
                f"| {d.get('dotnet_gen0_gc_per_s', 0):.2f} | {d.get('dotnet_gen1_gc_per_s', 0):.2f} "
                f"| {d.get('dotnet_gen2_gc_per_s', 0):.2f} | {d.get('dotnet_time_in_gc_pct', 0):.2f}% |"
            )

    lines.extend(["", "## 5. Сравнение транспортов (Hot Zipf RPS / p95 мс)", "", "| Сервер | UDP | TCP | DoT | DoH | DoQ |", "| --- | ---: | ---: | ---: | ---: | ---: |"])
    for srv in servers.values():
        tr = srv.get("transports", {})
        cells = []
        for proto in TRANSPORT_ORDER:
            if proto in tr:
                cells.append(f"{tr[proto].get('qps', 0):,.0f} / {tr[proto].get('p95_ms', 0):.1f} мс")
            else:
                cells.append("—")
        lines.append(f"| {srv['display_name']} | " + " | ".join(cells) + " |")

    (out_dir / "REPORT.md").write_text("\n".join(lines) + "\n", encoding="utf-8")


def _find_dejavu_fonts() -> tuple[Path, Path, Path]:
    ttf_dir = Path(matplotlib.get_data_path()) / "fonts" / "ttf"
    reg = ttf_dir / "DejaVuSans.ttf"
    bold = ttf_dir / "DejaVuSans-Bold.ttf"
    ital = ttf_dir / "DejaVuSans-Oblique.ttf"
    return reg, (bold if bold.exists() else reg), (ital if ital.exists() else reg)


def write_pdf_report(summary: dict[str, Any], chart_entries: list[tuple[Path, str]], out_dir: Path) -> Path | None:
    try:
        from fpdf import FPDF
    except ImportError:
        print("fpdf2 is not installed; skipping REPORT.pdf")
        return None

    reg_ttf, bold_ttf, ital_ttf = _find_dejavu_fonts()
    if not reg_ttf.exists():
        print(f"DejaVuSans.ttf not found at {reg_ttf}; skipping REPORT.pdf")
        return None

    meta = summary.get("meta", {})
    servers = summary.get("servers", {})

    class RussianReportPDF(FPDF):
        def header(self) -> None:
            if self.page_no() == 1:
                return
            self.set_font("DejaVu", "", 8)
            self.set_text_color(100, 116, 139)
            self.cell(0, 6, "Сравнительный анализ производительности DNS-серверов (Mendako Benchmark Suite)", align="L")
            self.ln(4)
            self.set_draw_color(226, 232, 240)
            self.line(12, self.get_y(), 198, self.get_y())
            self.ln(3)

        def footer(self) -> None:
            self.set_y(-12)
            self.set_font("DejaVu", "", 8)
            self.set_text_color(100, 116, 139)
            self.cell(0, 8, f"Страница {self.page_no()} из {{nb}}", align="C")

    pdf = RussianReportPDF(orientation="P", unit="mm", format="A4")
    pdf.set_margins(12, 12, 12)
    pdf.set_auto_page_break(auto=True, margin=15)
    pdf.alias_nb_pages()

    pdf.add_font("DejaVu", "", str(reg_ttf))
    pdf.add_font("DejaVu", "B", str(bold_ttf))
    pdf.add_font("DejaVu", "I", str(ital_ttf))

    def section_title(title: str) -> None:
        if pdf.get_y() > 250:
            pdf.add_page()
        pdf.ln(3)
        pdf.set_font("DejaVu", "B", 12)
        pdf.set_text_color(15, 23, 42)
        pdf.cell(0, 8, title, new_x="LMARGIN", new_y="NEXT")
        pdf.set_draw_color(203, 213, 225)
        pdf.line(12, pdf.get_y(), 198, pdf.get_y())
        pdf.ln(2.5)

    def draw_table(headers: list[str], rows: list[list[str]], col_widths: list[float], aligns: list[str]) -> None:
        line_h = 6.2
        if pdf.get_y() + line_h * (len(rows) + 2) > 280:
            pdf.add_page()

        # Header
        pdf.set_fill_color(241, 245, 249)
        pdf.set_draw_color(203, 213, 225)
        pdf.set_text_color(15, 23, 42)
        pdf.set_font("DejaVu", "B", 7.8)
        for h_txt, cw, al in zip(headers, col_widths, aligns):
            pdf.cell(cw, 7.0, h_txt, border=1, align=al, fill=True)
        pdf.ln()

        # Body rows
        pdf.set_font("DejaVu", "", 7.8)
        for r_idx, row in enumerate(rows):
            if pdf.get_y() + line_h > 280:
                pdf.add_page()
                pdf.set_fill_color(241, 245, 249)
                pdf.set_font("DejaVu", "B", 7.8)
                for h_txt, cw, al in zip(headers, col_widths, aligns):
                    pdf.cell(cw, 7.0, h_txt, border=1, align=al, fill=True)
                pdf.ln()
                pdf.set_font("DejaVu", "", 7.8)

            fill = r_idx % 2 == 1
            pdf.set_fill_color(248, 250, 252) if fill else pdf.set_fill_color(255, 255, 255)
            pdf.set_text_color(30, 41, 59)
            for cell_txt, cw, al in zip(row, col_widths, aligns):
                pdf.cell(cw, line_h, cell_txt, border=1, align=al, fill=fill)
            pdf.ln()
        pdf.ln(2)

    # Page 1: Title + Metadata + Tables 1..4
    pdf.add_page()
    pdf.set_font("DejaVu", "B", 16)
    pdf.set_text_color(15, 23, 42)
    pdf.cell(0, 9, "Отчёт по нагрузочному тестированию DNS-серверов", new_x="LMARGIN", new_y="NEXT")
    pdf.set_font("DejaVu", "", 9.5)
    pdf.set_text_color(71, 85, 105)
    pdf.cell(0, 6, "Сравнительный анализ пропускной способности, задержек, потребления CPU и памяти ОС / GC", new_x="LMARGIN", new_y="NEXT")
    pdf.ln(2)

    # Metadata summary card
    pdf.set_fill_color(248, 250, 252)
    pdf.set_draw_color(203, 213, 225)
    meta_lines = [
        f"Пресет: {meta.get('preset', '?')}   |   Повторов: {meta.get('repeats', '?')}   |   Пауза охлаждения: {meta.get('cooldown_secs', '?')} с   |   Задержка апстрима: {meta.get('upstream_delay_ms', '?')} мс",
        f"CPU сервера: {meta.get('server_cpus', '?')}   |   CPU генератора нагрузки (dnspyre): {meta.get('load_cpus', '?')}   |   Дата (UTC): {meta.get('timestamp_utc', '?')}",
    ] + _format_host_lines(meta)
    pdf.set_font("DejaVu", "", 8.0)
    pdf.set_text_color(30, 41, 59)
    for ml in meta_lines:
        pdf.multi_cell(0, 5.2, ml, border=1, fill=True, new_x="LMARGIN", new_y="NEXT")
    pdf.ln(2)

    # Table 1: Throughput
    section_title("1. Пропускная способность и эффективность кэширования (UDP)")
    t1_rows = []
    for srv in servers.values():
        c = srv.get("cold", {})
        h = srv.get("hot", {})
        cq = float(c.get("qps", 0))
        hq = float(h.get("qps", 0))
        sp = hq / cq if cq > 0 else 0.0
        t1_rows.append([
            srv["display_name"],
            f"{_fmt_int(cq)} ± {c.get('qps_std', 0):.0f}",
            f"{c.get('valid_success_pct', 0):.1f}%",
            f"{_fmt_int(hq)} ± {h.get('qps_std', 0):.0f}",
            f"{h.get('valid_success_pct', 0):.1f}%",
            f"{h.get('cache_hit_ratio_pct', 0):.1f}%",
            f"×{sp:.2f}",
        ])
    draw_table(
        ["Сервер", "Cold RPS ± σ", "Cold Valid", "Hot RPS ± σ", "Hot Valid", "Кэш-хиты", "Ускорение"],
        t1_rows,
        [32, 34, 21, 36, 21, 22, 20],
        ["L", "R", "R", "R", "R", "R", "R"],
    )

    # Table 2: Latencies
    section_title("2. Процентили задержек (Hot Zipf UDP, мс)")
    t2_rows = []
    for srv in servers.values():
        h = srv.get("hot", {})
        t2_rows.append([
            srv["display_name"],
            f"{h.get('p50_ms', 0):.2f}",
            f"{h.get('p75_ms', 0):.2f}",
            f"{h.get('p95_ms', 0):.2f}",
            f"{h.get('p99_ms', 0):.2f}",
            f"{h.get('p999_ms', 0):.2f}",
            f"{h.get('mean_ms', 0):.2f} ± {h.get('std_ms', 0):.2f}",
            f"{h.get('error_rate_pct', 0):.2f}%",
        ])
    draw_table(
        ["Сервер", "p50", "p75", "p95", "p99", "p99.9", "Среднее ± σ", "Ошибки"],
        t2_rows,
        [34, 18, 18, 18, 18, 20, 40, 20],
        ["L", "R", "R", "R", "R", "R", "R", "R"],
    )

    # Table 3: Transports
    section_title("3. Сравнение протоколов (Hot Zipf RPS / задержка p99 мс)")
    t3_rows = []
    for srv in servers.values():
        tr = srv.get("transports", {})
        row = [srv["display_name"]]
        for proto in TRANSPORT_ORDER:
            if proto in tr:
                row.append(f"{_fmt_int(tr[proto].get('qps', 0))} / {tr[proto].get('p99_ms', 0):.1f}")
            else:
                row.append("—")
        t3_rows.append(row)
    draw_table(
        ["Сервер", "UDP", "TCP", "DoT", "DoH", "DoQ"],
        t3_rows,
        [36, 30, 30, 30, 30, 30],
        ["L", "R", "R", "R", "R", "R"],
    )

    # Table 4: OS Resources
    section_title("4. Потребление CPU и памяти ОС (Hot Zipf UDP)")
    t4_rows = []
    for srv in servers.values():
        h = srv.get("hot", {})
        t4_rows.append([
            srv["display_name"],
            f"{h.get('avg_cpu_pct', 0):.1f}% / {h.get('peak_cpu_pct', 0):.1f}%",
            f"{h.get('cpu_user_pct', 0):.0f}% / {h.get('cpu_sys_pct', 0):.0f}%",
            f"{srv.get('idle_rss_mb', 0):.0f} / {h.get('peak_rss_mb', 0):.0f} / {h.get('settled_rss_mb', 0):.0f}",
            f"{h.get('rss_alloc_rate_mb_s', 0):.2f} / {h.get('rss_cleanup_rate_mb_s', 0):.2f}",
            f"{h.get('minflt_per_s', 0):,.0f}".replace(",", " "),
            f"{h.get('max_threads', 0):.0f}",
        ])
    draw_table(
        ["Сервер", "CPU Ср/Пик", "User/Sys", "RSS Прост/Пик/Спад", "RSS +/- (МБ/с)", "MinFlt/с", "Потоки"],
        t4_rows,
        [30, 27, 25, 38, 30, 20, 16],
        ["L", "R", "R", "R", "R", "R", "R"],
    )

    # Table 5: Mendako GC if present
    mendako = servers.get("mendako")
    if mendako and "dotnet_alloc_rate_mb_s" in mendako.get("hot", {}):
        section_title("5. Телеметрия сборщика мусора .NET GC (Mendako)")
        t5_rows = []
        rows_src = [("Cold UDP", mendako.get("cold", {})), ("Hot UDP", mendako.get("hot", {}))]
        for proto in TRANSPORT_ORDER:
            if proto in mendako.get("transports", {}):
                rows_src.append((TRANSPORT_LABELS[proto], mendako["transports"][proto]))
        for label, d in rows_src:
            if "dotnet_alloc_rate_mb_s" not in d:
                continue
            t5_rows.append([
                label,
                f"{d.get('dotnet_alloc_rate_mb_s', 0):.2f}",
                f"{d.get('dotnet_gc_cleanup_rate_mb_s', 0):.2f}",
                f"{d.get('dotnet_gc_heap_mb', 0):.1f}",
                f"{d.get('dotnet_loh_mb', 0):.1f}",
                f"{d.get('dotnet_gen0_gc_per_s', 0):.1f} / {d.get('dotnet_gen1_gc_per_s', 0):.1f} / {d.get('dotnet_gen2_gc_per_s', 0):.1f}",
                f"{d.get('dotnet_time_in_gc_pct', 0):.2f}%",
            ])
        draw_table(
            ["Режим", "Аллок. МБ/с", "Очистка МБ/с", "Heap МБ", "LOH МБ", "Gen0/1/2 (/с)", "% в GC"],
            t5_rows,
            [26, 26, 28, 22, 22, 40, 22],
            ["L", "R", "R", "R", "R", "R", "R"],
        )

    # Embedded Figures
    from PIL import Image

    pdf.add_page()
    section_title("6. Графики результатов измерений")
    usable_w = 186.0
    for idx, (img_path, caption) in enumerate(chart_entries, start=1):
        if not img_path.exists():
            continue
        with Image.open(img_path) as im:
            iw, ih = im.size
        disp_w = usable_w
        disp_h = disp_w * (ih / max(1, iw))
        max_h = 112.0 if idx != 5 else 135.0
        if disp_h > max_h:
            disp_h = max_h
            disp_w = disp_h * (iw / max(1, ih))

        needed_h = disp_h + 12.0
        if pdf.get_y() + needed_h > 280.0:
            pdf.add_page()

        x_left = (210.0 - disp_w) / 2.0
        pdf.image(str(img_path), x=x_left, w=disp_w, h=disp_h)
        pdf.ln(1.5)
        pdf.set_font("DejaVu", "I", 8.8)
        pdf.set_text_color(51, 65, 85)
        pdf.cell(0, 6, f"Рисунок {idx} — {caption}", align="C", new_x="LMARGIN", new_y="NEXT")
        pdf.ln(3)

    pdf_path = out_dir / "REPORT.pdf"
    pdf.output(str(pdf_path))
    return pdf_path


def main() -> None:
    parser = argparse.ArgumentParser(description="Построение графиков и отчёта DNS-бенчмарков")
    parser.add_argument("--results-dir", type=Path, default=Path("benchmarks/results"))
    args = parser.parse_args()

    results_dir = args.results_dir.resolve()
    summary_path = results_dir / "summary.json"
    summary = json.loads(summary_path.read_text(encoding="utf-8"))
    servers = summary.get("servers", {})
    meta = summary.get("meta", {})
    if not servers:
        print("В summary.json не найдены результаты серверов.")
        return

    setup_theme()
    chart_entries: list[tuple[Path, str]] = [
        (plot_cold_vs_hot(servers, results_dir), "Сравнение пропускной способности Холодного vs Горячего кэша (UDP) и доли попаданий в кэш."),
        (plot_ramp(servers, results_dir), "Кривые насыщения задержек (p50/p99) и индекс джиттера (p99/p50) при росте нагрузки."),
        (plot_transports(servers, results_dir), "Тепловая карта и сравнение пропускной способности по транспортным протоколам (UDP, TCP, DoT, DoH, DoQ)."),
        (plot_detailed_percentiles(servers, results_dir), "Детальный профиль процентилей задержек p10–p99.9 и размах распределения (Hot UDP)."),
        (plot_memory_and_cpu_over_time(servers, results_dir), "Динамика потребления физической памяти (RSS) и загрузки процессора (CPU) во времени."),
        (plot_cpu_per_core_and_split(servers, meta, results_dir), "Загрузка по ядрам CPU, разделение User/Kernel space и переключения контекста ОС."),
        (plot_memory_alloc_and_cleanup(servers, results_dir), "Жизненный цикл RSS, интенсивность роста/очистки памяти и частота Minor Page Faults."),
    ]
    gc_img = plot_mendako_dotnet_gc(servers, results_dir)
    if gc_img is not None:
        chart_entries.append((gc_img, "Профиль .NET GC сервера Mendako: аллокация/очистка управляемой кучи и поколения Gen0–Gen2."))
    chart_entries.append((plot_radar_and_pareto(servers, results_dir), "Интегральная лепестковая диаграмма и граница Парето (Память vs Стоимость CPU)."))

    write_markdown_report(summary, results_dir)
    pdf_path = write_pdf_report(summary, chart_entries, results_dir)
    print(f"Сгенерировано графиков: {len(chart_entries)}, REPORT.md" + (f" и {pdf_path.name}" if pdf_path else "") + f" в {results_dir}")


if __name__ == "__main__":
    main()
