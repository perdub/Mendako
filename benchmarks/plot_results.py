#!/usr/bin/env python3
"""Генерация графиков в светлой (белой) теме, Markdown-сводки и PDF-отчёта (RU / EN)."""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import statistics
from typing import Any

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np
import seaborn as sns

PALETTE = {
    "mendako": "#16A34A",     # Emerald Green
    "adguard": "#2563EB",     # Royal Blue
    "technitium": "#9333EA",  # Deep Violet
    "pihole": "#DC2626",      # Crimson Red
    "coredns": "#EA580C",     # Vivid Orange
    "unbound": "#DB2777",     # Magenta Pink (distinct from green/blue)
}

LINE_STYLES: dict[str, Any] = {
    "mendako": "-",
    "adguard": "-",
    "technitium": "--",
    "pihole": "-.",
    "coredns": ":",
    "unbound": (0, (5, 1.5, 1.5, 1.5)),
}

MARKERS = {
    "mendako": "o",
    "adguard": "s",
    "technitium": "^",
    "pihole": "D",
    "coredns": "v",
    "unbound": "P",
}

TRANSPORT_ORDER = ["udp", "tcp", "dot", "doh", "doq"]
TRANSPORT_LABELS = {
    "udp": "UDP",
    "tcp": "TCP",
    "dot": "DoT",
    "doh": "DoH",
    "doq": "DoQ",
}

TEXTS: dict[str, dict[str, Any]] = {
    "ru": {
        "ms": "мс",
        "mb": "МБ",
        "mb_s": "МБ/с",
        "rps": "RPS",
        "sec": "с",
        "no_ramp": "Нет данных ступенчатой нагрузки",
        # 01
        "c1_cold": "Холодный кэш (Cold UDP)",
        "c1_hot": "Горячий кэш (Hot Zipf UDP)",
        "c1_title": "Пропускная способность: Холодный vs Горячий кэш (среднее ± σ)",
        "c1_ylabel": "Запросов в секунду (RPS)",
        "c1_hit": "Попадания в кэш (Hot Hit %)",
        "c1_valid": "Успешные ответы (Valid %)",
        "c1_xlabel2": "Доля (%)",
        "c1_title2": "Эффективность кэша и доля валидных ответов",
        # 02 & 02b (Ramp-up time-series)
        "c2_title1": "Динамика обработки запросов при наращивании нагрузки (Время → RPS)",
        "c2_title_log": "Динамика обработки запросов (Логарифмическая шкала RPS)",
        "c2_xlabel": "Время от старта наращивания нагрузки (сек)",
        "c2_ylabel1": "Обработано запросов в секунду (RPS)",
        "c2_ylabel_log": "Обработано запросов в секунду (RPS, лог. шкала)",
        "c2_target": "Заданная нагрузка (Target RPS)",
        "c2b_title_rss": "Потребление памяти (RSS) при наращивании нагрузки",
        "c2b_ylabel_rss": "Память процесса RSS (МБ)",
        "c2b_title_cpu": "Загрузка процессора (CPU) при наращивании нагрузки",
        "c2b_ylabel_cpu": "Загрузка CPU (%)",
        "c2b_title_ok": "Доля валидных ответов при наращивании нагрузки",
        "c2b_ylabel_ok": "Валидные ответы (%)",
        # 03
        "c3_cbar": "Относительно лидера в транспорте (%)",
        "c3_title1": "Тепловая карта транспортов: RPS и задержка p99",
        "c3_ylabel2": "Запросов в секунду (RPS, лог. шкала)",
        "c3_title2": "Сравнение пропускной способности по протоколам",
        # 04
        "c4_ylabel1": "Задержка, мс (лог. шкала)",
        "c4_xlabel1": "Процентиль распределения",
        "c4_title1": "Профиль задержек p10 → p99.9 (Горячий кэш UDP)",
        "c4_xlabel2": "Задержка, мс — [min | p25..p75 | p99], медиана ▌, среднее ◇",
        "c4_title2": "Размах и межквартильный диапазон задержек (Hot UDP)",
        # 05
        "c5_cooldown": "↓ Спад нагрузки / очистка памяти",
        "c5_stopped": "✕ сбой/остановка (~{t:.0f}с, {ok:.0f}% OK)",
        "c5_title1_hr": "Динамика потребления физической памяти (RSS) во времени (Hot Cache + Settle)",
        "c5_ylabel1": "Память процесса RSS (МБ)",
        "c5_title2_hr": "Динамика загрузки процессора (CPU) во времени",
        "c5_ylabel2_hr": "Суммарная загрузка CPU (%)",
        "c5_xlabel_hr": "Время от старта теста (сек)",
        "c5_idle": "Простой",
        "c5_settled": "Охлаждение",
        "c5_title1_fb": "Эволюция потребления памяти (RSS) по этапам прогона",
        "c5_title2_fb": "Эволюция загрузки CPU по этапам прогона",
        "c5_ylabel2_fb": "Средняя загрузка CPU (%)",
        "c5_xlabel_fb": "Хронологические этапы тестирования",
        # 06
        "c6_core": "Ядро",
        "c6_ylabel1": "Загрузка ядра (%)",
        "c6_title1": "Загрузка по ядрам CPU",
        "c6_user": "User space (код сервера)",
        "c6_sys": "Kernel space (сокеты / ядро)",
        "c6_ylabel2": "Процессорное время (%)",
        "c6_title2": "User vs Kernel Space (Hot UDP)",
        "c6_xlabel3": "Максимум потоков ОС (Threads)",
        "c6_ylabel3": "Переключения контекста / сек (symlog)",
        "c6_title3": "Цена конкурентности (размер = RPS)",
        # 07
        "c7_idle": "Простой (Idle)",
        "c7_peak": "Пик под нагрузкой",
        "c7_settled": "После спада (Settled)",
        "c7_xlabel1": "Физическая память RSS (МБ)",
        "c7_title1": "Жизненный цикл RSS памяти",
        "c7_alloc": "Рост RSS (+МБ/с)",
        "c7_clean": "Очистка RSS (-МБ/с)",
        "c7_ylabel2": "Скорость изменения (МБ/с)",
        "c7_title2": "Интенсивность роста vs очистки RSS",
        "c7_ylabel3": "Страничных ошибок / сек",
        "c7_title3": "Частота Minor Page Faults (ОС)",
        # 08
        "c8_alloc": "Аллокация .NET (МБ/с)",
        "c8_clean": "Очистка GC (МБ/с)",
        "c8_ylabel1": "Скорость (МБ/с)",
        "c8_title1": "Mendako .NET: Скорость аллокаций vs Очистка GC",
        "c8_heap": "GC Куча (Heap МБ)",
        "c8_loh": "Большие объекты (LOH МБ)",
        "c8_gen": "с",
        "c8_ylabel2r": "Частота сборок GC (сборок / сек)",
        "c8_ylabel2": "Размер управляемой памяти (МБ)",
        "c8_title2": "Mendako .NET: Куча (Heap/LOH) и поколения GC",
        "c8_diag_title1": "Mendako .NET: Сегменты GC-кучи (dotnet-dump eeheap -gc)",
        "c8_diag_ylabel1": "Размер (МБ)",
        "c8_diag_title2": "Mendako .NET: Топ живых типов в куче (dotnet-gcdump)",
        "c8_diag_xlabel2": "Занимаемая память (МБ)",
        "s5_diag": "5. Анализ работы .NET GC, памяти и CPU (5 инструментов диагностики)",
        "s5_sub": "Потребление памяти объектами: количество и места использования (gcroot, Top 50)",
        "s5_counters": "Мониторинг .NET Runtime под нагрузкой (dotnet-counters)",
        "s5_cpu": "Горячие точки CPU: где тратится процессорное время (dotnet-trace topN, Top 50)",
        "h5_diag": ["Инструмент", "Артефакт / статус", "Основные показатели"],
        "h5_counters": ["Счётчик System.Runtime", "Среднее ± σ", "Пик / Последнее", "Ед."],
        "h5_types": ["Тип объекта (.NET)", "Кол-во", "Память (МБ / %)", "Где используется (цепочка GC Root)"],
        "h5_cpu": ["#", "Метод / функция (.NET)", "Self (Exc %)", "Total (Inc %)", "Сэмплы (Exc/Inc)"],
        "c8b_title1": "Mendako .NET: Топ-15 методов по CPU Self Time (Exclusive %)",
        "c8b_title2": "Mendako .NET: Топ-15 путей вызова CPU (Inclusive %)",
        "c8b_xlabel": "Доля процессорного времени (%)",
        "c8c_title1": "Mendako .NET (dotnet-counters): Аллокации (МБ/с) и % времени в GC",
        "c8c_title2": "Mendako .NET (dotnet-counters): Загрузка CPU (%) и размер GC-кучи (МБ)",
        "c8c_cap_cpu": "Профиль CPU Mendako (dotnet-trace cpu-sampling): горячие методы Exclusive и Inclusive Top 15.",
        "c8c_cap_cnt": "Динамика счётчиков .NET Runtime (dotnet-counters): аллокации, паузы GC, CPU и размер кучи под нагрузкой.",
        # 09
        "c9_cats": ["Холодный\nRPS", "Горячий\nRPS", "Низкая p99\nзадержка", "Экономия\nпамяти", "Эффективность\nCPU"],
        "c9_title1": "Интегральный профиль серверов (больше = лучше)",
        "c9_xlabel2": "Пиковое потребление памяти RSS (МБ) — меньше лучше ←",
        "c9_ylabel2": "Затраты CPU (%) на 10 000 RPS — меньше лучше ↓",
        "c9_title2": "Баланс Парето: Память vs Стоимость CPU под нагрузкой",
        # Captions & report
        "captions": [
            "Сравнение пропускной способности Холодного vs Горячего кэша (UDP) и доли попаданий в кэш.",
            "Обработано запросов в секунду (RPS) во времени по мере пошагового наращивания нагрузки.",
            "Обработано запросов в секунду (RPS) во времени в логарифмическом масштабе.",
            "Динамика памяти RSS, загрузки CPU и доли валидных ответов во времени при наращивании нагрузки.",
            "Тепловая карта и сравнение пропускной способности по транспортным протоколам (UDP, TCP, DoT, DoH, DoQ).",
            "Детальный профиль процентилей задержек p10–p99.9 и размах распределения (Hot UDP).",
            "Динамика потребления физической памяти (RSS) и загрузки процессора (CPU) во времени.",
            "Загрузка по ядрам CPU, разделение User/Kernel space и переключения контекста ОС.",
            "Жизненный цикл RSS, интенсивность роста/очистки памяти и частота Minor Page Faults.",
            "Профиль .NET GC сервера Mendako: аллокация/очистка управляемой кучи и поколения Gen0–Gen2.",
            "Интегральная лепестковая диаграмма и граница Парето (Память vs Стоимость CPU).",
        ],
        "host_hdr": "Хост",
        "host_ram": "ГБ RAM",
        "host_os": "ОС",
        "host_kernel": "ядро",
        "host_multi_cpu": "Обнаружено {n} разных моделей CPU на раннерах серверов (см. таблицу ниже)",
        "pdf_header": "Сравнительный анализ производительности DNS-серверов (Mendako Benchmark Suite)",
        "pdf_page": "Страница {n} из {nb}",
        "pdf_title": "Отчёт по нагрузочному тестированию DNS-серверов",
        "pdf_subtitle": "Сравнительный анализ пропускной способности, задержек, потребления CPU и памяти ОС / GC",
        "meta_line1": "Пресет: {preset}   |   Повторов: {repeats}   |   Пауза охлаждения: {cool} с   |   Задержка апстрима: {delay} мс",
        "meta_line2": "CPU сервера: {scpu}   |   CPU генератора нагрузки (dnspyre): {lcpu}   |   Дата (UTC): {ts}",
        "md_title": "# Результаты бенчмарков DNS-серверов",
        "md_meta1": "- **Пресет**: `{preset}` | **Повторы**: `{repeats}` | **Пауза охлаждения**: `{cool}с` | **Задержка апстрима**: `{delay} мс`",
        "md_meta2": "- **Привязка ядер**: сервер `{scpu}`, генератор нагрузки `{lcpu}` | **Дата (UTC)**: `{ts}`",
        "s1": "1. Пропускная способность и эффективность кэширования (UDP)",
        "h1": ["Сервер", "Cold RPS ± σ", "Cold Valid", "Hot RPS ± σ", "Hot Valid", "Кэш-хиты", "Ускорение"],
        "s_rel": "Относительная разница ({base} к конкурентам: × и %)",
        "h_rel": ["Конкурент", "Cold", "Hot", "UDP", "TCP", "DoT", "DoH", "DoQ", "CPU эфф."],
        "s_prof": "Сравнение профилей GC и памяти Mendako (MENDAKO_PROFILE)",
        "h_prof": ["Профиль", "Cold RPS", "Hot RPS", "p99 мс", "CPU Ср/Пик", "RSS Прост/Пик/Спад", "Δ Пик RSS"],
        "prof_title1": "Mendako: Пропускная способность по профилям (RPS)",
        "prof_title2": "Mendako: Память ОС по профилям (RSS, МБ)",
        "prof_cap": "Сравнение профилей запуска Mendako (performance, balanced, low-memory): пропускная способность и RSS.",
        "s2": "2. Процентили задержек (Hot Zipf UDP, мс)",
        "h2": ["Сервер", "p50", "p75", "p95", "p99", "p99.9", "Среднее ± σ", "Ошибки"],
        "s3": "3. Сравнение протоколов (Hot Zipf RPS / задержка p99 мс)",
        "s4": "4. Потребление CPU и памяти ОС (Hot Zipf UDP)",
        "h4": ["Сервер", "CPU Ср/Пик", "User/Sys", "RSS Прост/Пик/Спад", "RSS +/- (МБ/с)", "MinFlt/с", "Потоки"],
        "s5": "5. Телеметрия сборщика мусора .NET GC (Mendako)",
        "h5": ["Режим", "Аллок. МБ/с", "Очистка МБ/с", "Heap МБ", "LOH МБ", "Gen0/1/2 (/с)", "% в GC"],
        "s_hosts": "0. Характеристики CPU и раннеров по каждому серверу",
        "h_hosts": ["Сервер", "Модель CPU", "Ядра / МГц / L3", "ISA / Гипервизор", "RAM / ОС / Хост"],
        "s_indiv": "Детальные результаты каждого отдельного сервера и проходов",
        "h_indiv": ["Проход", "Cold RPS", "Hot RPS", "p50 мс", "p99 мс", "Valid %", "CPU Ср/Пик", "RSS Пик/Спад"],
        "indiv_cpu": "CPU раннера",
        "s6": "6. Графики результатов измерений",
        "fig_prefix": "Рисунок {idx} — {cap}",
    },
    "en": {
        "ms": "ms",
        "mb": "MB",
        "mb_s": "MB/s",
        "rps": "RPS",
        "sec": "s",
        "no_ramp": "No ramp-up data",
        # 01
        "c1_cold": "Cold Cache (UDP)",
        "c1_hot": "Hot Cache (Zipf UDP)",
        "c1_title": "Throughput: Cold vs Hot Cache (mean ± σ)",
        "c1_ylabel": "Requests / sec (RPS)",
        "c1_hit": "Cache Hit Ratio (Hot %)",
        "c1_valid": "Valid Responses (%)",
        "c1_xlabel2": "Share (%)",
        "c1_title2": "Cache Efficiency & Valid Answer Rate",
        # 02 & 02b (Ramp-up time-series)
        "c2_title1": "Processed Requests/s (RPS) Over Time During Load Ramp-Up",
        "c2_title_log": "Processed Requests/s (RPS) Over Time (Log Scale)",
        "c2_xlabel": "Elapsed Time Since Ramp-Up Start (seconds)",
        "c2_ylabel1": "Processed Requests / sec (RPS)",
        "c2_ylabel_log": "Processed Requests / sec (RPS, log scale)",
        "c2_target": "Target Load (RPS)",
        "c2b_title_rss": "Memory Usage (RSS) Over Time During Ramp-Up",
        "c2b_ylabel_rss": "Process RSS Memory (MB)",
        "c2b_title_cpu": "CPU Utilization Over Time During Ramp-Up",
        "c2b_ylabel_cpu": "CPU Utilization (%)",
        "c2b_title_ok": "Valid Response Rate Over Time During Ramp-Up",
        "c2b_ylabel_ok": "Valid Answers (%)",
        # 03
        "c3_cbar": "Relative to Transport Leader (%)",
        "c3_title1": "Transport Matrix: RPS and p99 Latency Heatmap",
        "c3_ylabel2": "Requests / sec (RPS, log scale)",
        "c3_title2": "Throughput Comparison Across Protocols",
        # 04
        "c4_ylabel1": "Latency, ms (log scale)",
        "c4_xlabel1": "Latency Percentile",
        "c4_title1": "Latency Profile p10 → p99.9 (Hot Cache UDP)",
        "c4_xlabel2": "Latency, ms — range [min | p25..p75 | p99], median ▌, mean ◇",
        "c4_title2": "Latency Spread & IQR Distribution (Hot UDP)",
        # 05
        "c5_cooldown": "↓ Load end / cooldown phase",
        "c5_stopped": "✕ stopped (~{t:.0f}s, {ok:.0f}% OK)",
        "c5_title1_hr": "Memory Consumption (RSS) Over Time (Hot Cache + Settle)",
        "c5_ylabel1": "Process RSS Memory (MB)",
        "c5_title2_hr": "CPU Utilization Over Time",
        "c5_ylabel2_hr": "Total CPU Utilization (%)",
        "c5_xlabel_hr": "Elapsed Time (seconds)",
        "c5_idle": "Idle",
        "c5_settled": "Cooldown",
        "c5_title1_fb": "Memory Consumption (RSS) Across Benchmark Stages",
        "c5_title2_fb": "CPU Utilization Across Benchmark Stages",
        "c5_ylabel2_fb": "Average CPU Utilization (%)",
        "c5_xlabel_fb": "Chronological Benchmark Stages",
        # 06
        "c6_core": "Core",
        "c6_ylabel1": "Core Utilization (%)",
        "c6_title1": "Per-Core CPU Utilization",
        "c6_user": "User space (server logic)",
        "c6_sys": "Kernel space (sockets / kernel)",
        "c6_ylabel2": "CPU Time (%)",
        "c6_title2": "User vs Kernel Space Split (Hot UDP)",
        "c6_xlabel3": "Peak OS Threads",
        "c6_ylabel3": "Context Switches / sec (symlog)",
        "c6_title3": "Concurrency Overhead (bubble size = RPS)",
        # 07
        "c7_idle": "Idle",
        "c7_peak": "Peak Under Load",
        "c7_settled": "Settled (Post-Burst)",
        "c7_xlabel1": "Physical Memory RSS (MB)",
        "c7_title1": "Process RSS Lifecycle",
        "c7_alloc": "RSS Growth (+MB/s)",
        "c7_clean": "RSS Reclamation (-MB/s)",
        "c7_ylabel2": "Rate of Change (MB/s)",
        "c7_title2": "RSS Allocation vs Reclamation Rate",
        "c7_ylabel3": "Minor Page Faults / sec",
        "c7_title3": "OS Minor Page Fault Rate",
        # 08
        "c8_alloc": ".NET Alloc Rate (MB/s)",
        "c8_clean": "GC Cleanup Rate (MB/s)",
        "c8_ylabel1": "Throughput (MB/s)",
        "c8_title1": "Mendako .NET: Managed Alloc vs GC Cleanup Rate",
        "c8_heap": "GC Heap (MB)",
        "c8_loh": "Large Object Heap (LOH MB)",
        "c8_gen": "s",
        "c8_ylabel2r": "GC Collections / sec",
        "c8_ylabel2": "Managed Memory Size (MB)",
        "c8_title2": "Mendako .NET: Heap / LOH & GC Generations",
        "c8_diag_title1": "Mendako .NET: GC Heap Segments (dotnet-dump eeheap -gc)",
        "c8_diag_ylabel1": "Size (MB)",
        "c8_diag_title2": "Mendako .NET: Top Retained Managed Types (dotnet-gcdump)",
        "c8_diag_xlabel2": "Retained Size (MB)",
        "s5_diag": "5. Standalone .NET GC, Heap & CPU Diagnostics (5 Tools)",
        "s5_sub": "Object Memory Consumption: Instance Counts & Where Used (gcroot, Top 50)",
        "s5_counters": "Runtime Counters Under Load (dotnet-counters)",
        "s5_cpu": "CPU Hotspots: Where CPU Time Is Spent (dotnet-trace topN, Top 50)",
        "h5_diag": ["Tool", "Artifact / Status", "Key Findings"],
        "h5_counters": ["System.Runtime Counter", "Mean ± σ", "Max / Last", "Unit"],
        "h5_types": ["Managed Type", "Objects", "Memory (MB / %)", "Where Used (GC Root Chain)"],
        "h5_cpu": ["#", "Method / Function (.NET)", "Self (Exc %)", "Total (Inc %)", "Samples (Exc/Inc)"],
        "c8b_title1": "Mendako .NET: Top 15 Methods by CPU Self Time (Exclusive %)",
        "c8b_title2": "Mendako .NET: Top 15 Call Paths by CPU Time (Inclusive %)",
        "c8b_xlabel": "CPU Share (%)",
        "c8c_title1": "Mendako .NET (dotnet-counters): Allocation Rate (MB/s) & % Time in GC",
        "c8c_title2": "Mendako .NET (dotnet-counters): CPU Usage (%) & GC Heap Size (MB)",
        "c8c_cap_cpu": "Mendako .NET CPU hotspots (dotnet-trace cpu-sampling): Top 15 Exclusive and Inclusive methods.",
        "c8c_cap_cnt": "Mendako .NET runtime counters timeline (dotnet-counters): allocation rate, % time in GC, CPU, and GC heap.",
        # 09
        "c9_cats": ["Cold\nRPS", "Hot\nRPS", "Low p99\nLatency", "Memory\nEfficiency", "CPU\nEfficiency"],
        "c9_title1": "Normalized Server Profile (higher = better)",
        "c9_xlabel2": "Peak RSS Memory (MB) — lower is better ←",
        "c9_ylabel2": "CPU Cost (%) per 10,000 RPS — lower is better ↓",
        "c9_title2": "Pareto Efficiency: Memory vs CPU Cost Under Load",
        # Captions & report
        "captions": [
            "Cold vs Hot cache throughput (UDP) and cache hit / valid response percentages.",
            "Processed requests/sec (RPS) over time across stepwise load ramp-up.",
            "Processed requests/sec (RPS) over time on a logarithmic scale.",
            "Memory RSS, CPU utilization, and valid answer rate over time across load ramp-up.",
            "Transport protocol comparison heatmap (RPS & p99 latency) and log-scale throughput across UDP, TCP, DoT, DoH, DoQ.",
            "Detailed latency percentile profile p10–p99.9 and IQR spread (Hot Cache UDP).",
            "Physical memory (RSS) and CPU utilization trajectories over time.",
            "Per-core CPU load, User vs Kernel space split, and OS context switches vs threads.",
            "OS memory lifecycle (Idle -> Peak -> Settled), RSS alloc/cleanup rates, and minor page faults.",
            "Mendako .NET GC telemetry: managed allocation/cleanup rates, Heap/LOH size, and Gen0-Gen2 collection rates.",
            "Multi-axis normalized server radar profile and Memory vs CPU Pareto frontier.",
        ],
        "host_hdr": "Host",
        "host_ram": "GB RAM",
        "host_os": "OS",
        "host_kernel": "kernel",
        "host_multi_cpu": "{n} distinct CPU models across per-server runners (see table below)",
        "pdf_header": "DNS Server Performance & Resource Benchmark Report (Mendako Benchmark Suite)",
        "pdf_page": "Page {n} of {nb}",
        "pdf_title": "DNS Server Load & Resource Benchmark Report",
        "pdf_subtitle": "Comparative analysis of throughput, tail latency, CPU utilization, OS memory, and .NET GC",
        "meta_line1": "Preset: {preset}   |   Repeats: {repeats}   |   Cooldown: {cool} s   |   Upstream delay: {delay} ms",
        "meta_line2": "Server CPUs: {scpu}   |   Load generator CPUs (dnspyre): {lcpu}   |   Timestamp (UTC): {ts}",
        "md_title": "# DNS Server Benchmark Results",
        "md_meta1": "- **Preset**: `{preset}` | **Repeats**: `{repeats}` | **Cooldown**: `{cool}s` | **Upstream Delay**: `{delay} ms`",
        "md_meta2": "- **CPU Pinning**: server `{scpu}`, load generator `{lcpu}` | **Timestamp (UTC)**: `{ts}`",
        "s1": "1. Throughput & Caching Efficiency (UDP)",
        "h1": ["Server", "Cold RPS ± σ", "Cold Valid", "Hot RPS ± σ", "Hot Valid", "Cache Hit", "Speedup"],
        "s_rel": "Relative Difference ({base} vs Competitors: × and %)",
        "h_rel": ["Competitor", "Cold", "Hot", "UDP", "TCP", "DoT", "DoH", "DoQ", "CPU Eff."],
        "s_prof": "Mendako GC & Memory Profile Comparison (MENDAKO_PROFILE)",
        "h_prof": ["Profile", "Cold RPS", "Hot RPS", "p99 ms", "CPU Avg/Peak", "RSS Idle/Peak/Set", "Peak RSS Δ"],
        "prof_title1": "Mendako Profiles: Throughput (Cold vs Hot Zipf RPS)",
        "prof_title2": "Mendako Profiles: OS Memory Usage (RSS, MB)",
        "prof_cap": "Comparison of Mendako startup GC profiles (performance, balanced, low-memory): throughput vs OS RSS.",
        "s2": "2. Latency Percentiles (Hot Zipf UDP, ms)",
        "h2": ["Server", "p50", "p75", "p95", "p99", "p99.9", "Mean ± σ", "Error %"],
        "s3": "3. Transport Comparison (Hot Zipf RPS / p99 ms)",
        "s4": "4. CPU & OS Memory Consumption (Hot Zipf UDP)",
        "h4": ["Server", "CPU Avg/Peak", "User/Sys", "RSS Idle/Peak/Set", "RSS +/- (MB/s)", "MinFlt/s", "Threads"],
        "s5": "5. .NET Runtime & GC Telemetry (Mendako)",
        "h5": ["Phase", "Alloc MB/s", "Cleanup MB/s", "Heap MB", "LOH MB", "Gen0/1/2 (/s)", "% in GC"],
        "s_hosts": "0. Runner CPU & Hardware Specifications per Server",
        "h_hosts": ["Server", "CPU Model", "Cores / MHz / L3", "ISA / Hypervisor", "RAM / OS / Host"],
        "s_indiv": "Individual Server & Per-Pass Breakdown",
        "h_indiv": ["Pass", "Cold RPS", "Hot RPS", "p50 ms", "p99 ms", "Valid %", "CPU Avg/Peak", "RSS Peak/Set"],
        "indiv_cpu": "Runner CPU",
        "s6": "6. Benchmark Charts",
        "fig_prefix": "Figure {idx} — {cap}",
    },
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


def _srv_linestyle(key: str) -> Any:
    return LINE_STYLES.get(key, "-")


def _srv_marker(key: str) -> str:
    return MARKERS.get(key, "o")


def _fmt_int(val: float) -> str:
    return f"{val:,.0f}".replace(",", " ")


def plot_cold_vs_hot(servers: dict[str, Any], out_dir: Path, tr: dict[str, Any]) -> Path:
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
        label=tr["c1_cold"], color="#60A5FA", edgecolor="#1D4ED8", linewidth=0.7, alpha=0.92,
    )
    bars2 = ax1.bar(
        x + width / 2, hot_qps, width, yerr=hot_err, capsize=4,
        label=tr["c1_hot"], color="#22C55E", edgecolor="#15803D", linewidth=0.7, alpha=0.92,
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

    ax1.set_title(tr["c1_title"], pad=10, fontweight="bold")
    ax1.set_ylabel(tr["c1_ylabel"])
    ax1.set_xticks(x)
    ax1.set_xticklabels(labels, rotation=15, ha="right")
    ax1.legend(loc="upper left")

    y_pos = np.arange(len(names))
    h_bar = 0.34
    ax2.barh(y_pos - h_bar / 2, hot_hits, h_bar, label=tr["c1_hit"], color="#0EA5E9", edgecolor="#0369A1", linewidth=0.7)
    ax2.barh(y_pos + h_bar / 2, hot_valid, h_bar, label=tr["c1_valid"], color="#10B981", edgecolor="#047857", linewidth=0.7)
    ax2.set_xlim(0, 118)
    ax2.set_yticks(y_pos)
    ax2.set_yticklabels(labels)
    ax2.invert_yaxis()
    ax2.set_xlabel(tr["c1_xlabel2"])
    ax2.set_title(tr["c1_title2"], pad=10, fontweight="bold")
    for idx in range(len(names)):
        ax2.text(hot_hits[idx] + 1.5, idx - h_bar / 2, f"{hot_hits[idx]:.1f}%", va="center", fontsize=8, color="#0369A1")
        ax2.text(hot_valid[idx] + 1.5, idx + h_bar / 2, f"{hot_valid[idx]:.1f}%", va="center", fontsize=8, color="#047857")
    ax2.legend(loc="lower left", fontsize=8.5)

    fig.tight_layout()
    out = out_dir / "01_cold_vs_hot_qps.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def _ramp_step_duration(meta: dict[str, Any], step: dict[str, Any]) -> float:
    if step.get("step_duration_s"):
        return float(step["step_duration_s"])
    if step.get("load_duration_s"):
        return float(step["load_duration_s"])
    preset = str(meta.get("preset", "balanced"))
    return {"quick": 6.0, "balanced": 10.0, "thorough": 15.0}.get(preset, 10.0)


def plot_ramp(servers: dict[str, Any], meta: dict[str, Any], out_dir: Path, tr: dict[str, Any]) -> tuple[Path, Path, Path]:
    """Строит графики наращивания нагрузки: (1) Время -> RPS (лин.), (2) Лог. шкала RPS, (3) RSS / CPU / Valid %."""
    from matplotlib.ticker import FixedFormatter, FixedLocator

    all_targets_map: dict[int, float] = {}
    for srv in servers.values():
        for step in srv.get("ramp", []):
            tgt = int(step.get("target_rps", 0))
            if tgt > 0:
                all_targets_map[tgt] = _ramp_step_duration(meta, step)
    ordered_targets = sorted(all_targets_map.keys())

    step_bounds: dict[int, tuple[float, float]] = {}
    t_acc = 0.0
    for tgt in ordered_targets:
        dur = all_targets_map[tgt]
        step_bounds[tgt] = (t_acc, t_acc + dur)
        t_acc += dur
    total_time = t_acc

    def _render_ramp_qps(log_scale: bool, out_name: str, title_txt: str, ylabel_txt: str) -> Path:
        fig_r, ax = plt.subplots(figsize=(13.5, 6.0))
        if ordered_targets:
            tx, ty = [0.0], [float(ordered_targets[0])]
            for tgt in ordered_targets:
                t0, t1 = step_bounds[tgt]
                tx.extend([t0, t1])
                ty.extend([float(tgt), float(tgt)])
            ax.plot(tx, ty, color="#64748B", linestyle="--", linewidth=1.6, alpha=0.85, label=tr["c2_target"], zorder=2)

            for t0, _ in step_bounds.values():
                ax.axvline(t0, color="#E2E8F0", linestyle="-", linewidth=0.9, zorder=1)
            ax.axvline(total_time, color="#E2E8F0", linestyle="-", linewidth=0.9, zorder=1)

            for idx_srv, (key, srv) in enumerate(servers.items()):
                ramp = srv.get("ramp", [])
                if not ramp:
                    continue
                xs_pts, ys_pts, es_pts = [], [], []
                for step in sorted(ramp, key=lambda s: int(s.get("target_rps", 0))):
                    tgt = int(step.get("target_rps", 0))
                    if tgt not in step_bounds:
                        continue
                    t0, t1 = step_bounds[tgt]
                    t_mid = 0.5 * (t0 + t1)
                    xs_pts.append(t_mid)
                    q_val = float(step.get("qps", 0.0))
                    ys_pts.append(max(1.0, q_val) if log_scale else q_val)
                    es_pts.append(float(step.get("qps_std", 0.0)))
                c = _srv_color(key)
                ls = _srv_linestyle(key)
                mk = _srv_marker(key)
                xs_arr, ys_arr, es_arr = np.array(xs_pts), np.array(ys_pts), np.array(es_pts)
                ax.plot(
                    xs_arr, ys_arr, marker=mk, linestyle=ls, linewidth=2.3, markersize=6.5,
                    color=c, label=srv["display_name"], zorder=4 + idx_srv * 0.1,
                )
                if np.any(es_arr > 0):
                    low = np.maximum(1.0 if log_scale else 0.0, ys_arr - es_arr)
                    ax.fill_between(xs_arr, low, ys_arr + es_arr, color=c, alpha=0.12, zorder=3)

            max_q = max([float(s.get("qps", 0)) for srv in servers.values() for s in srv.get("ramp", [])] + [float(max(ordered_targets))])
            if log_scale:
                min_q = max(500.0, min(ordered_targets) * 0.7)
                ax.set_yscale("log")
                ax.set_ylim(min_q, max_q * 1.45)
                ticks = [t for t in ordered_targets if min_q <= t <= max_q * 1.4]
                if ticks:
                    ax.yaxis.set_major_locator(FixedLocator(ticks))
                    ax.yaxis.set_major_formatter(FixedFormatter([f"{t // 1000}k" if t >= 1000 else str(t) for t in ticks]))
                label_y = max_q * 1.24
            else:
                ax.set_ylim(0, max_q * 1.18)
                label_y = max_q * 1.11
            ax.set_xlim(0, max(1.0, total_time))
            for tgt in ordered_targets:
                t0, t1 = step_bounds[tgt]
                lbl = f"{tgt // 1000}k" if tgt >= 1000 else str(tgt)
                ax.text(0.5 * (t0 + t1), label_y, lbl, ha="center", va="center", fontsize=8, color="#475569", fontweight="bold")
            ax.set_title(title_txt, pad=28, fontweight="bold")
            ax.set_xlabel(tr["c2_xlabel"])
            ax.set_ylabel(ylabel_txt)
            ax.legend(bbox_to_anchor=(0.5, 1.01), loc="lower center", ncol=7, fontsize=8.0)
        else:
            ax.text(0.5, 0.5, tr["no_ramp"], ha="center", va="center", transform=ax.transAxes)

        fig_r.tight_layout()
        out_p = out_dir / out_name
        fig_r.savefig(out_p)
        plt.close(fig_r)
        return out_p

    out1 = _render_ramp_qps(False, "02_ramp_throughput_over_time.png", tr["c2_title1"], tr["c2_ylabel1"])
    out_log = _render_ramp_qps(True, "02c_ramp_throughput_log.png", tr["c2_title_log"], tr["c2_ylabel_log"])

    # 2. Дополнительный график в той же оси времени: Память RSS(t), CPU(t), Valid %(t)
    fig2, (ax_rss, ax_cpu, ax_ok) = plt.subplots(3, 1, figsize=(13.5, 10.2), sharex=True)
    if ordered_targets:
        for t0, _ in step_bounds.values():
            for a in (ax_rss, ax_cpu, ax_ok):
                a.axvline(t0, color="#E2E8F0", linestyle="-", linewidth=0.9, zorder=1)

        for key, srv in servers.items():
            ramp = srv.get("ramp", [])
            if not ramp:
                continue
            c = _srv_color(key)
            ls = _srv_linestyle(key)
            mk = _srv_marker(key)
            xs_step, rss_step, rss_err, cpu_step, cpu_err, ok_step = [], [], [], [], [], []
            rss_hires_t, rss_hires_v, cpu_hires_t, cpu_hires_v = [], [], [], []

            for step in sorted(ramp, key=lambda s: int(s.get("target_rps", 0))):
                tgt = int(step.get("target_rps", 0))
                if tgt not in step_bounds:
                    continue
                t0, t1 = step_bounds[tgt]
                t_mid = 0.5 * (t0 + t1)
                xs_step.append(t_mid)
                rss_step.append(float(step.get("avg_rss_mb", 0.0)))
                rss_err.append(float(step.get("avg_rss_mb_std", 0.0)))
                cpu_step.append(float(step.get("avg_cpu_pct", 0.0)))
                cpu_err.append(float(step.get("avg_cpu_pct_std", 0.0)))
                ok_step.append(float(step.get("valid_success_pct", 100.0)))

                for p in (step.get("rss_timeline") or []):
                    rss_hires_t.append(t0 + float(p[0]))
                    rss_hires_v.append(float(p[1]))
                for p in (step.get("cpu_timeline") or []):
                    cpu_hires_t.append(t0 + float(p[0]))
                    cpu_hires_v.append(float(p[1]))

            if len(rss_hires_t) >= 4:
                ax_rss.plot(rss_hires_t, rss_hires_v, linestyle=ls, linewidth=2.1, color=c, label=srv["display_name"])
            else:
                xr, yr, er = np.array(xs_step), np.array(rss_step), np.array(rss_err)
                ax_rss.plot(xr, yr, marker=mk, linestyle=ls, linewidth=2.2, markersize=5, color=c, label=srv["display_name"])
                if np.any(er > 0):
                    ax_rss.fill_between(xr, np.maximum(0, yr - er), yr + er, color=c, alpha=0.14)

            if len(cpu_hires_t) >= 4:
                ax_cpu.plot(cpu_hires_t, cpu_hires_v, linestyle=ls, linewidth=2.1, color=c, label=srv["display_name"])
            else:
                xc, yc, ec = np.array(xs_step), np.array(cpu_step), np.array(cpu_err)
                ax_cpu.plot(xc, yc, marker=mk, linestyle=ls, linewidth=2.2, markersize=5, color=c, label=srv["display_name"])
                if np.any(ec > 0):
                    ax_cpu.fill_between(xc, np.maximum(0, yc - ec), yc + ec, color=c, alpha=0.14)

            ax_ok.plot(xs_step, ok_step, marker=mk, linestyle=ls, linewidth=2.1, markersize=5.5, color=c, label=srv["display_name"])

        ax_rss.set_title(tr["c2b_title_rss"], pad=24, fontweight="bold")
        ax_rss.set_ylabel(tr["c2b_ylabel_rss"])
        ax_rss.legend(bbox_to_anchor=(0.5, 1.01), loc="lower center", ncol=6, fontsize=8.5)

        ax_cpu.set_title(tr["c2b_title_cpu"], pad=8, fontweight="bold")
        ax_cpu.set_ylabel(tr["c2b_ylabel_cpu"])

        ax_ok.set_title(tr["c2b_title_ok"], pad=8, fontweight="bold")
        ax_ok.set_ylabel(tr["c2b_ylabel_ok"])
        ax_ok.set_ylim(-5, 108)
        ax_ok.set_xlabel(tr["c2_xlabel"])
        ax_ok.set_xlim(0, max(1.0, total_time))
    else:
        ax_rss.text(0.5, 0.5, tr["no_ramp"], ha="center", va="center", transform=ax_rss.transAxes)

    fig2.tight_layout()
    out2 = out_dir / "02b_ramp_resources_over_time.png"
    fig2.savefig(out2)
    plt.close(fig2)
    return out1, out_log, out2


def plot_transports(servers: dict[str, Any], out_dir: Path, tr: dict[str, Any]) -> Path:
    names = list(servers.keys())
    labels = [servers[s]["display_name"] for s in names]
    present = [p for p in TRANSPORT_ORDER if any(p in servers[s].get("transports", {}) for s in names)]
    if not present:
        present = TRANSPORT_ORDER

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(15.0, 5.8), gridspec_kw={"width_ratios": [1.15, 1.25]})
    mat_norm = np.zeros((len(names), len(present)))
    annot = np.empty((len(names), len(present)), dtype=object)

    for j, proto in enumerate(present):
        col_vals = [float(servers[s].get("transports", {}).get(proto, {}).get("qps", 0.0)) for s in names]
        col_max = max(col_vals) if max(col_vals) > 0 else 1.0
        for i, s in enumerate(names):
            t_data = servers[s].get("transports", {}).get(proto)
            if t_data and t_data.get("qps", 0) > 0:
                qps = float(t_data["qps"])
                p99_ms = float(t_data.get("p99_ms", 0))
                mat_norm[i, j] = (qps / col_max) * 100.0
                annot[i, j] = f"{_fmt_int(qps)}\n(p99: {p99_ms:.1f} {tr['ms']})"
            else:
                mat_norm[i, j] = np.nan
                annot[i, j] = "—"

    mask = np.isnan(mat_norm)
    cmap = sns.color_palette("YlGn", as_cmap=True)
    cmap.set_bad("#F1F5F9")
    sns.heatmap(
        mat_norm, mask=mask, annot=annot, fmt="", cmap=cmap, vmin=0, vmax=100,
        linewidths=1.0, linecolor="#FFFFFF", cbar_kws={"label": tr["c3_cbar"]},
        ax=ax1, annot_kws={"fontsize": 8.5, "fontweight": "bold"},
    )
    ax1.set_xticklabels([TRANSPORT_LABELS[p] for p in present], fontweight="bold")
    ax1.set_yticklabels(labels, rotation=0)
    ax1.set_title(tr["c3_title1"], pad=10, fontweight="bold")

    x = np.arange(len(present))
    n = len(names)
    width = 0.78 / max(1, n)
    for i, key in enumerate(names):
        vals = [max(0.0, float(servers[key].get("transports", {}).get(proto, {}).get("qps", 0.0))) for proto in present]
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
                    lbl, xy=(b.get_x() + b.get_width() / 2, h),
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
    ax2.set_ylabel(tr["c3_ylabel2"])
    ax2.set_title(tr["c3_title2"], pad=10, fontweight="bold")
    ax2.legend(loc="upper right", ncol=2, fontsize=8)

    fig.tight_layout()
    out = out_dir / "03_transports_comparison.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_detailed_percentiles(servers: dict[str, Any], out_dir: Path, tr: dict[str, Any]) -> Path:
    pct_keys = ["p10_ms", "p25_ms", "p50_ms", "p75_ms", "p90_ms", "p95_ms", "p99_ms", "p999_ms"]
    pct_labels = ["p10", "p25", "p50", "p75", "p90", "p95", "p99", "p99.9"]
    xs = np.arange(len(pct_keys))

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(14.5, 5.8))
    for key, srv in servers.items():
        hot = srv.get("hot", {})
        if not hot:
            continue
        vals = [max(0.01, float(hot.get(pk, 0))) for pk in pct_keys]
        ax1.plot(
            xs, vals, marker=_srv_marker(key), linestyle=_srv_linestyle(key),
            linewidth=2.2, markersize=5.5, label=srv["display_name"], color=_srv_color(key),
        )

    ax1.set_yscale("log")
    ax1.set_xticks(xs)
    ax1.set_xticklabels(pct_labels)
    ax1.set_ylabel(tr["c4_ylabel1"])
    ax1.set_xlabel(tr["c4_xlabel1"])
    ax1.set_title(tr["c4_title1"], pad=10, fontweight="bold")
    ax1.legend(loc="upper left", fontsize=8.5)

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

        ax2.plot([vmin, p99], [i, i], color=c, linewidth=2.0, alpha=0.65)
        ax2.plot([vmin, vmin], [i - 0.15, i + 0.15], color=c, linewidth=1.8, alpha=0.8)
        ax2.plot([p99, p99], [i - 0.15, i + 0.15], color=c, linewidth=1.8, alpha=0.8)
        ax2.barh(i, p75 - p25, left=p25, height=0.42, color=c, alpha=0.35, edgecolor=c, linewidth=1.5)
        ax2.plot([p50, p50], [i - 0.21, i + 0.21], color="#0F172A", linewidth=2.5, zorder=5)
        ax2.scatter([mean], [i], marker="D", s=38, color="#FFFFFF", edgecolor="#0F172A", linewidth=1.2, zorder=6)
        ax2.text(p99 * 1.12, i, f"p50={p50:.2f} / p99={p99:.2f} {tr['ms']}", va="center", fontsize=8, color="#334155")

    ax2.set_xscale("log")
    max_p99 = max((float(servers[k].get("hot", {}).get("p99_ms", 1.0)) for k in names), default=10.0)
    ax2.set_xlim(0.02, max(10.0, max_p99 * 6.0))
    ax2.set_yticks(y_pos)
    ax2.set_yticklabels([servers[k]["display_name"] for k in names])
    ax2.invert_yaxis()
    ax2.set_xlabel(tr["c4_xlabel2"])
    ax2.set_title(tr["c4_title2"], pad=10, fontweight="bold")

    fig.tight_layout()
    out = out_dir / "04_latency_percentiles_detailed.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_memory_and_cpu_over_time(servers: dict[str, Any], out_dir: Path, tr: dict[str, Any]) -> Path:
    names = list(servers.keys())
    has_hires = any(
        isinstance(servers[s].get("hot", {}).get("rss_timeline"), list)
        and len(servers[s].get("hot", {}).get("rss_timeline", [])) >= 3
        for s in names
    )

    fig, (ax1, ax2) = plt.subplots(2, 1, figsize=(13.5, 8.6), sharex=has_hires)

    if has_hires:
        max_load_t = 0.0
        max_t_all = 0.0
        for key in names:
            srv = servers[key]
            c = _srv_color(key)
            ls = _srv_linestyle(key)
            mk = _srv_marker(key)
            hot = srv.get("hot", {})
            rss_tl = hot.get("rss_timeline") or []
            cpu_tl = hot.get("cpu_timeline") or []
            load_dur = float(hot.get("load_duration_s", 0.0))
            valid_pct = float(hot.get("valid_success_pct", 100.0))
            if load_dur > max_load_t:
                max_load_t = load_dur

            if rss_tl:
                ts = np.array([p[0] for p in rss_tl], dtype=float)
                max_t_all = max(max_t_all, float(ts[-1]))
                mean_r = np.array([p[1] for p in rss_tl], dtype=float)
                std_r = np.array([p[2] if len(p) > 2 else 0.0 for p in rss_tl], dtype=float)
                ax1.plot(
                    ts, mean_r, linestyle=ls, marker=mk, markevery=6, markersize=5,
                    linewidth=2.3, color=c, label=srv["display_name"],
                )
                if np.any(std_r > 0):
                    ax1.fill_between(ts, np.maximum(0, mean_r - std_r), mean_r + std_r, color=c, alpha=0.14)

            if cpu_tl:
                ts_c = np.array([p[0] for p in cpu_tl], dtype=float)
                max_t_all = max(max_t_all, float(ts_c[-1]))
                mean_c = np.array([p[1] for p in cpu_tl], dtype=float)
                std_c = np.array([p[2] if len(p) > 2 else 0.0 for p in cpu_tl], dtype=float)
                ax2.plot(
                    ts_c, mean_c, linestyle=ls, marker=mk, markevery=6, markersize=5,
                    linewidth=2.2, color=c, label=srv["display_name"],
                )
                if np.any(std_c > 0):
                    ax2.fill_between(ts_c, np.maximum(0, mean_c - std_c), mean_c + std_c, color=c, alpha=0.14)

        if max_load_t > 0:
            for key in names:
                srv = servers[key]
                c = _srv_color(key)
                hot = srv.get("hot", {})
                rss_tl = hot.get("rss_timeline") or []
                cpu_tl = hot.get("cpu_timeline") or []
                valid_pct = float(hot.get("valid_success_pct", 100.0))
                if rss_tl and float(rss_tl[-1][0]) < max_load_t * 0.78:
                    tx_end, ry_end = float(rss_tl[-1][0]), float(rss_tl[-1][1])
                    ax1.scatter([tx_end], [ry_end], marker="X", s=90, color=c, edgecolor="#0F172A", linewidth=1.0, zorder=8)
                    ax1.annotate(
                        tr["c5_stopped"].format(t=tx_end, ok=valid_pct),
                        xy=(tx_end, ry_end),
                        xytext=(8, 12), textcoords="offset points",
                        fontsize=8, fontweight="bold", color=c,
                        bbox={"boxstyle": "round,pad=0.2", "facecolor": "#FFFFFF", "edgecolor": c, "alpha": 0.9},
                    )
                if cpu_tl and float(cpu_tl[-1][0]) < max_load_t * 0.78:
                    tx_end, cy_end = float(cpu_tl[-1][0]), float(cpu_tl[-1][1])
                    ax2.scatter([tx_end], [cy_end], marker="X", s=90, color=c, edgecolor="#0F172A", linewidth=1.0, zorder=8)

            for ax in (ax1, ax2):
                ax.axvline(max_load_t, color="#475569", linestyle=":", linewidth=1.4)
            y0, y1 = ax1.get_ylim()
            place_left = max_t_all > 0 and max_load_t > 0.72 * max_t_all
            ax1.annotate(
                tr["c5_cooldown"],
                xy=(max_load_t, y0 + 0.14 * (y1 - y0)),
                xytext=(-8 if place_left else 8, 0), textcoords="offset points",
                ha="right" if place_left else "left",
                fontsize=8.5, color="#334155", fontweight="bold",
                bbox={"boxstyle": "round,pad=0.25", "facecolor": "#F8FAFC", "edgecolor": "#CBD5E1"},
            )

        ax1.set_title(tr["c5_title1_hr"], pad=28, fontweight="bold")
        ax1.set_ylabel(tr["c5_ylabel1"])
        ax1.legend(bbox_to_anchor=(0.5, 1.01), loc="lower center", ncol=6, fontsize=8.5)

        ax2.set_title(tr["c5_title2_hr"], pad=28, fontweight="bold")
        ax2.set_ylabel(tr["c5_ylabel2_hr"])
        ax2.set_xlabel(tr["c5_xlabel_hr"])
        ax2.legend(bbox_to_anchor=(0.5, 1.01), loc="lower center", ncol=6, fontsize=8.5)
    else:
        max_ramp = max((len(servers[s].get("ramp", [])) for s in names), default=0)
        present_tr = [p for p in TRANSPORT_ORDER if any(p in servers[s].get("transports", {}) for s in names)]

        stage_labels = [tr["c5_idle"], "Cold UDP", "Hot UDP"]
        stage_labels += [f"Ramp #{i+1}" for i in range(max_ramp)]
        stage_labels += [TRANSPORT_LABELS[p] for p in present_tr]
        stage_labels.append(tr["c5_settled"])

        xs = np.arange(len(stage_labels))
        for key in names:
            srv = servers[key]
            c = _srv_color(key)
            idle = float(srv.get("idle_rss_mb", 0.0))
            cold = srv.get("cold", {})
            hot = srv.get("hot", {})
            ramp = srv.get("ramp", [])
            tr_map = srv.get("transports", {})

            rss_pts: list[float] = [idle, float(cold.get("avg_rss_mb", idle)), float(hot.get("avg_rss_mb", idle))]
            cpu_pts: list[float] = [0.0, float(cold.get("avg_cpu_pct", 0.0)), float(hot.get("avg_cpu_pct", 0.0))]
            for i in range(max_ramp):
                if i < len(ramp):
                    rss_pts.append(float(ramp[i].get("avg_rss_mb", np.nan)))
                    cpu_pts.append(float(ramp[i].get("avg_cpu_pct", np.nan)))
                else:
                    rss_pts.append(np.nan)
                    cpu_pts.append(np.nan)
            for proto in present_tr:
                if proto in tr_map:
                    rss_pts.append(float(tr_map[proto].get("avg_rss_mb", np.nan)))
                    cpu_pts.append(float(tr_map[proto].get("avg_cpu_pct", np.nan)))
                else:
                    rss_pts.append(np.nan)
                    cpu_pts.append(np.nan)
            rss_pts.append(float(hot.get("settled_rss_mb", np.nan)))
            cpu_pts.append(0.0)

            ax1.plot(xs, rss_pts, marker="o", linewidth=2.2, markersize=5, color=c, label=srv["display_name"])
            ax2.plot(xs, cpu_pts, marker="o", linewidth=2.2, markersize=5, color=c, label=srv["display_name"])

        ax1.set_xticks(xs)
        ax1.set_xticklabels(stage_labels, rotation=22, ha="right", fontsize=8.5)
        ax1.set_ylabel(tr["c5_ylabel1"])
        ax1.set_title(tr["c5_title1_fb"], pad=28, fontweight="bold")
        ax1.legend(bbox_to_anchor=(0.5, 1.01), loc="lower center", ncol=6, fontsize=8.5)

        ax2.set_xticks(xs)
        ax2.set_xticklabels(stage_labels, rotation=22, ha="right", fontsize=8.5)
        ax2.set_ylabel(tr["c5_ylabel2_fb"])
        ax2.set_xlabel(tr["c5_xlabel_fb"])
        ax2.set_title(tr["c5_title2_fb"], pad=28, fontweight="bold")
        ax2.legend(bbox_to_anchor=(0.5, 1.01), loc="lower center", ncol=6, fontsize=8.5)

    fig.tight_layout()
    out = out_dir / "05_memory_and_cpu_over_time.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_cpu_per_core_and_split(servers: dict[str, Any], meta: dict[str, Any], out_dir: Path, tr: dict[str, Any]) -> Path:
    names = list(servers.keys())
    labels = [servers[s]["display_name"] for s in names]

    all_cores: set[str] = set()
    for s in names:
        all_cores.update((servers[s].get("hot", {}).get("per_core_cpu_pct") or {}).keys())
    core_list = sorted(all_cores, key=lambda x: int(x)) if all_cores else ["0"]

    fig, (ax1, ax2, ax3) = plt.subplots(1, 3, figsize=(16.5, 5.5))

    x = np.arange(len(names))
    w = 0.72 / max(1, len(core_list))
    core_colors = ["#2563EB", "#0EA5E9", "#0D9488", "#8B5CF6", "#D97706", "#DC2626"]
    for idx, cid in enumerate(core_list):
        vals = [float(servers[s].get("hot", {}).get("per_core_cpu_pct", {}).get(cid, 0)) for s in names]
        offset = (idx - (len(core_list) - 1) / 2) * w
        ax1.bar(x + offset, vals, w * 0.92, label=f"{tr['c6_core']} {cid}", color=core_colors[idx % len(core_colors)], alpha=0.9)
    ax1.set_xticks(x)
    ax1.set_xticklabels(labels, rotation=18, ha="right")
    ax1.set_ylabel(tr["c6_ylabel1"])
    ax1.set_ylim(0, 112)
    ax1.set_title(f"{tr['c6_title1']} ({meta.get('server_cpus', '?')})", pad=10, fontweight="bold")
    ax1.legend(loc="upper right", fontsize=8)

    user_vals = [float(servers[s].get("hot", {}).get("cpu_user_pct", 0)) for s in names]
    sys_vals = [float(servers[s].get("hot", {}).get("cpu_sys_pct", 0)) for s in names]
    ax2.bar(x, user_vals, 0.56, label=tr["c6_user"], color="#3B82F6", alpha=0.9)
    ax2.bar(x, sys_vals, 0.56, bottom=user_vals, label=tr["c6_sys"], color="#F97316", alpha=0.9)
    for i in range(len(names)):
        tot = user_vals[i] + sys_vals[i]
        if tot > 0:
            ax2.text(i, tot + 2.5, f"{tot:.0f}%", ha="center", va="bottom", fontsize=8, fontweight="bold", color="#1E293B")
    ax2.set_xticks(x)
    ax2.set_xticklabels(labels, rotation=18, ha="right")
    ax2.set_ylim(0, max((u + s for u, s in zip(user_vals, sys_vals)), default=100.0) * 1.25)
    ax2.set_ylabel(tr["c6_ylabel2"])
    ax2.set_title(tr["c6_title2"], pad=10, fontweight="bold")
    ax2.legend(loc="upper right", fontsize=8)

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
        ax3.scatter([threads], [ctx_s], s=max(90, qps / 160.0), color=c, alpha=0.82, edgecolor="#0F172A", linewidth=1.2)
        dx, dy = label_offsets.get(s, (6, 4))
        ax3.annotate(
            f"{servers[s]['display_name']}\n({_fmt_int(qps)} rps)",
            xy=(threads, ctx_s), xytext=(dx, dy), textcoords="offset points", fontsize=7.6, color="#1E293B",
        )
    ax3.set_yscale("symlog", linthresh=300)
    ax3.set_xlim(0, max(20.0, max_thr * 1.18))
    _, cur_y_top = ax3.get_ylim()
    ax3.set_ylim(-50, max(2000.0, cur_y_top * 2.2))
    ax3.set_xlabel(tr["c6_xlabel3"])
    ax3.set_ylabel(tr["c6_ylabel3"])
    ax3.set_title(tr["c6_title3"], pad=10, fontweight="bold")

    fig.tight_layout()
    out = out_dir / "06_cpu_per_core_and_split.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_memory_alloc_and_cleanup(servers: dict[str, Any], out_dir: Path, tr: dict[str, Any]) -> Path:
    names = list(servers.keys())
    labels = [servers[s]["display_name"] for s in names]

    idle_rss = [float(servers[s].get("idle_rss_mb", 0)) for s in names]
    peak_rss = [float(servers[s].get("hot", {}).get("peak_rss_mb", 0)) for s in names]
    settled_rss = [float(servers[s].get("hot", {}).get("settled_rss_mb", 0)) for s in names]
    alloc_rate = [float(servers[s].get("hot", {}).get("rss_alloc_rate_mb_s", 0)) for s in names]
    cleanup_rate = [float(servers[s].get("hot", {}).get("rss_cleanup_rate_mb_s", 0)) for s in names]
    minflt = [float(servers[s].get("hot", {}).get("minflt_per_s", 0)) for s in names]

    fig, (ax1, ax2, ax3) = plt.subplots(1, 3, figsize=(16.5, 5.5))

    y = np.arange(len(names))
    for i in range(len(names)):
        lo = min(idle_rss[i], peak_rss[i], settled_rss[i])
        hi = max(idle_rss[i], peak_rss[i], settled_rss[i])
        ax1.plot([lo, hi], [i, i], color="#94A3B8", linewidth=2.2, zorder=1)
    ax1.scatter(idle_rss, y, s=70, color="#64748B", label=tr["c7_idle"], zorder=3)
    ax1.scatter(peak_rss, y, s=90, marker="^", color="#DC2626", label=tr["c7_peak"], zorder=4)
    ax1.scatter(settled_rss, y, s=75, marker="s", color="#16A34A", label=tr["c7_settled"], zorder=5)
    for i in range(len(names)):
        recl = max(0.0, peak_rss[i] - settled_rss[i])
        ax1.text(peak_rss[i] + 3, i, f"{peak_rss[i]:.0f} {tr['mb']} (-{recl:.1f})", va="center", fontsize=8, color="#334155")
    ax1.set_yticks(y)
    ax1.set_yticklabels(labels)
    ax1.invert_yaxis()
    ax1.set_xlim(0, max(peak_rss + [50.0]) * 1.32)
    ax1.set_xlabel(tr["c7_xlabel1"])
    ax1.set_title(tr["c7_title1"], pad=10, fontweight="bold")
    ax1.legend(loc="lower right", fontsize=8)

    x = np.arange(len(names))
    w = 0.36
    ax2.bar(x - w / 2, alloc_rate, w, label=tr["c7_alloc"], color="#EF4444", alpha=0.88)
    ax2.bar(x + w / 2, cleanup_rate, w, label=tr["c7_clean"], color="#10B981", alpha=0.88)
    ax2.set_xticks(x)
    ax2.set_xticklabels(labels, rotation=18, ha="right")
    ax2.set_ylabel(tr["c7_ylabel2"])
    ax2.set_title(tr["c7_title2"], pad=10, fontweight="bold")
    ax2.legend(loc="upper right", fontsize=8)

    bars3 = ax3.bar(x, minflt, 0.56, color=[_srv_color(s) for s in names], alpha=0.9)
    for b in bars3:
        h = b.get_height()
        ax3.annotate(_fmt_int(h), xy=(b.get_x() + b.get_width() / 2, h), xytext=(0, 3), textcoords="offset points", ha="center", fontsize=8)
    ax3.set_xticks(x)
    ax3.set_xticklabels(labels, rotation=18, ha="right")
    ax3.set_ylabel(tr["c7_ylabel3"])
    ax3.set_title(tr["c7_title3"], pad=10, fontweight="bold")

    fig.tight_layout()
    out = out_dir / "07_memory_alloc_and_cleanup.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_mendako_gc_diagnostics(gc_analysis: dict[str, Any] | None, out_dir: Path, tr: dict[str, Any]) -> Path | None:
    if not gc_analysis:
        return None
    dump_info = gc_analysis.get("dotnet_dump", {}) or {}
    gcdump_info = gc_analysis.get("dotnet_gcdump", {}) or {}
    top_types = (
        gc_analysis.get("consumption_report")
        or gcdump_info.get("top_types")
        or dump_info.get("dumpheap_top_types")
        or []
    )[:15]

    seg_labels = ["Gen0", "Gen1", "Gen2", "LOH", "POH", "Total GC"]
    seg_vals = [
        float(dump_info.get("gen0_mb", 0.0)),
        float(dump_info.get("gen1_mb", 0.0)),
        float(dump_info.get("gen2_mb", 0.0)),
        float(dump_info.get("loh_mb", 0.0)),
        float(dump_info.get("poh_mb", 0.0)),
        float(dump_info.get("gc_heap_mb", 0.0)),
    ]
    if sum(seg_vals) <= 0 and not top_types:
        return None

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(15.5, 6.8))

    colors = ["#22C55E", "#3B82F6", "#6366F1", "#A855F7", "#EC4899", "#0F172A"]
    x = np.arange(len(seg_labels))
    bars = ax1.bar(x, seg_vals, width=0.55, color=colors, alpha=0.9)
    for b in bars:
        h = b.get_height()
        ax1.annotate(
            f"{h:.2f}",
            xy=(b.get_x() + b.get_width() / 2, h),
            xytext=(0, 3),
            textcoords="offset points",
            ha="center",
            fontsize=8,
        )
    ax1.set_xticks(x)
    ax1.set_xticklabels(seg_labels)
    ax1.set_ylim(0, max(seg_vals + [1.0]) * 1.2)
    ax1.set_ylabel(tr["c8_diag_ylabel1"])
    ax1.set_title(tr["c8_diag_title1"], pad=10, fontweight="bold")

    if top_types:
        shown = list(reversed(top_types))
        t_names = [
            (t["type"] if len(t["type"]) <= 38 else "…" + t["type"][-37:])
            for t in shown
        ]
        t_mbs = [float(t.get("mb", 0.0)) for t in shown]
        t_cnts = [int(t.get("count", 0)) for t in shown]
        y = np.arange(len(shown))
        hbars = ax2.barh(y, t_mbs, color="#2563EB", alpha=0.88)
        for i, b in enumerate(hbars):
            w = b.get_width()
            ax2.annotate(
                f"{w:.2f} MB ({t_cnts[i]:,})",
                xy=(w, b.get_y() + b.get_height() / 2),
                xytext=(4, 0),
                textcoords="offset points",
                va="center",
                fontsize=7.5,
            )
        ax2.set_yticks(y)
        ax2.set_yticklabels(t_names, fontsize=7.8)
        ax2.set_xlim(0, max(t_mbs + [0.1]) * 1.38)
        ax2.set_xlabel(tr["c8_diag_xlabel2"])
        ax2.set_title(tr["c8_diag_title2"], pad=10, fontweight="bold")
    else:
        ax2.axis("off")

    fig.tight_layout()
    out = out_dir / "08_mendako_dotnet_gc.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_mendako_cpu_hotspots(gc_analysis: dict[str, Any] | None, out_dir: Path, tr: dict[str, Any]) -> Path | None:
    if not gc_analysis:
        return None
    cpu = gc_analysis.get("cpu_profile", {}) or {}
    exc = (cpu.get("top_exclusive") or [])[:15]
    inc = (cpu.get("top_inclusive") or [])[:15]
    if not exc and not inc:
        return None

    def short_fn(fn: str) -> str:
        s = fn.split("(", 1)[0].strip()
        if len(s) > 42:
            s = "…" + s[-41:]
        return s

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(15.5, 6.8))

    if exc:
        shown = list(reversed(exc))
        labels = [short_fn(x["function"]) for x in shown]
        vals = [float(x.get("exclusive_pct", 0.0)) for x in shown]
        y = np.arange(len(shown))
        bars = ax1.barh(y, vals, color="#DC2626", alpha=0.88)
        for i, b in enumerate(bars):
            w = b.get_width()
            ax1.annotate(
                f"{w:.2f}%",
                xy=(w, b.get_y() + b.get_height() / 2),
                xytext=(4, 0),
                textcoords="offset points",
                va="center",
                fontsize=7.6,
            )
        ax1.set_yticks(y)
        ax1.set_yticklabels(labels, fontsize=7.6)
        ax1.set_xlim(0, max(vals + [1.0]) * 1.22)
        ax1.set_xlabel(tr["c8b_xlabel"])
        ax1.set_title(tr["c8b_title1"], pad=10, fontweight="bold")
    else:
        ax1.axis("off")

    if inc:
        shown = list(reversed(inc))
        labels = [short_fn(x["function"]) for x in shown]
        vals = [float(x.get("inclusive_pct", 0.0)) for x in shown]
        y = np.arange(len(shown))
        bars = ax2.barh(y, vals, color="#EA580C", alpha=0.88)
        for i, b in enumerate(bars):
            w = b.get_width()
            ax2.annotate(
                f"{w:.2f}%",
                xy=(w, b.get_y() + b.get_height() / 2),
                xytext=(4, 0),
                textcoords="offset points",
                va="center",
                fontsize=7.6,
            )
        ax2.set_yticks(y)
        ax2.set_yticklabels(labels, fontsize=7.6)
        ax2.set_xlim(0, max(vals + [1.0]) * 1.22)
        ax2.set_xlabel(tr["c8b_xlabel"])
        ax2.set_title(tr["c8b_title2"], pad=10, fontweight="bold")
    else:
        ax2.axis("off")

    fig.tight_layout()
    out = out_dir / "08b_mendako_cpu_hotspots.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_mendako_counters_timeline(gc_analysis: dict[str, Any] | None, out_dir: Path, tr: dict[str, Any]) -> Path | None:
    if not gc_analysis:
        return None
    tl = (gc_analysis.get("dotnet_counters") or {}).get("timelines") or {}
    alloc = tl.get("alloc_rate_b_s") or []
    gc_pct = tl.get("time_in_gc_pct") or []
    cpu_pct = tl.get("cpu_usage_pct") or []
    heap_mb = tl.get("gc_heap_mb") or []
    if not alloc and not cpu_pct and not heap_mb:
        return None

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(15.0, 5.2))
    if alloc:
        ax1.plot([p[0] for p in alloc], [p[1] / (1024.0 * 1024.0) for p in alloc], color="#F59E0B", lw=2.0, marker="o", ms=3.5, label="Alloc MB/s")
    ax1.set_xlabel(tr["sec"])
    ax1.set_ylabel("MB/s")
    ax1.set_title(tr["c8c_title1"], pad=10, fontweight="bold")
    if gc_pct:
        ax1_r = ax1.twinx()
        ax1_r.plot([p[0] for p in gc_pct], [p[1] for p in gc_pct], color="#DC2626", lw=1.8, linestyle="--", label="% in GC")
        ax1_r.spines["top"].set_visible(False)
        ax1_r.set_ylabel("% in GC")
        h1, l1 = ax1.get_legend_handles_labels()
        h2, l2 = ax1_r.get_legend_handles_labels()
        ax1.legend(h1 + h2, l1 + l2, loc="upper right", fontsize=8)
    else:
        ax1.legend(loc="upper right", fontsize=8)

    if cpu_pct:
        ax2.plot([p[0] for p in cpu_pct], [p[1] for p in cpu_pct], color="#2563EB", lw=2.0, marker="s", ms=3.5, label="CPU %")
    ax2.set_xlabel(tr["sec"])
    ax2.set_ylabel("CPU %")
    ax2.set_title(tr["c8c_title2"], pad=10, fontweight="bold")
    if heap_mb:
        ax2_r = ax2.twinx()
        ax2_r.plot([p[0] for p in heap_mb], [p[1] for p in heap_mb], color="#16A34A", lw=1.8, linestyle="--", label="GC Heap MB")
        ax2_r.spines["top"].set_visible(False)
        ax2_r.set_ylabel("GC Heap MB")
        h1, l1 = ax2.get_legend_handles_labels()
        h2, l2 = ax2_r.get_legend_handles_labels()
        ax2.legend(h1 + h2, l1 + l2, loc="upper right", fontsize=8)
    else:
        ax2.legend(loc="upper right", fontsize=8)

    fig.tight_layout()
    out = out_dir / "08c_mendako_counters_timeline.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_mendako_dotnet_gc(servers: dict[str, Any], out_dir: Path, tr: dict[str, Any]) -> Path | None:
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
        t_data = mendako.get("transports", {}).get(proto, {})
        if "dotnet_alloc_rate_mb_s" in t_data:
            phases.append(t_data)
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

    b1 = ax1.bar(x - w / 2, alloc, w, label=tr["c8_alloc"], color="#F59E0B", alpha=0.92)
    b2 = ax1.bar(x + w / 2, cleanup, w, label=tr["c8_clean"], color="#16A34A", alpha=0.92)
    for i, b in enumerate(b1):
        h = b.get_height()
        ax1.annotate(f"{h:.1f}\n(GC {gc_pct[i]:.1f}%)", xy=(b.get_x() + b.get_width() / 2, h), xytext=(0, 3), textcoords="offset points", ha="center", fontsize=7.5)
    for b in b2:
        h = b.get_height()
        ax1.annotate(f"{h:.1f}", xy=(b.get_x() + b.get_width() / 2, h), xytext=(0, 3), textcoords="offset points", ha="center", fontsize=7.5)
    ax1.set_xticks(x)
    ax1.set_xticklabels(phase_labels)
    ax1.set_ylim(0, max(alloc + cleanup + [1.0]) * 1.25)
    ax1.set_ylabel(tr["c8_ylabel1"])
    ax1.set_title(tr["c8_title1"], pad=10, fontweight="bold")
    ax1.legend(loc="upper right", fontsize=8.5)

    ax2.bar(x - w / 2, heap, w, label=tr["c8_heap"], color="#2563EB", alpha=0.88)
    ax2.bar(x + w / 2, loh, w, label=tr["c8_loh"], color="#8B5CF6", alpha=0.88)
    ax2_r = ax2.twinx()
    gunit = tr["c8_gen"]
    ax2_r.plot(x, gen0, marker="o", color="#DC2626", linewidth=2.0, label=f"Gen0 / {gunit}")
    ax2_r.plot(x, gen1, marker="s", color="#D97706", linewidth=1.6, linestyle="--", label=f"Gen1 / {gunit}")
    ax2_r.plot(x, gen2, marker="^", color="#0F172A", linewidth=1.5, linestyle=":", label=f"Gen2 / {gunit}")
    ax2_r.spines["top"].set_visible(False)
    ax2_r.set_ylabel(tr["c8_ylabel2r"])
    ax2.set_xticks(x)
    ax2.set_xticklabels(phase_labels)
    ax2.set_ylabel(tr["c8_ylabel2"])
    ax2.set_title(tr["c8_title2"], pad=10, fontweight="bold")

    h1, l1 = ax2.get_legend_handles_labels()
    h2, l2 = ax2_r.get_legend_handles_labels()
    ax2.legend(h1 + h2, l1 + l2, loc="upper right", fontsize=7.8)

    fig.tight_layout()
    out = out_dir / "08_mendako_dotnet_gc.png"
    fig.savefig(out)
    plt.close(fig)
    return out


def plot_radar_and_pareto(servers: dict[str, Any], out_dir: Path, tr: dict[str, Any]) -> Path:
    names = list(servers.keys())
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
    norm = {k: [v / (max(arr) if max(arr) > 0 else 1.0) for v in arr] for k, arr in metrics_raw.items()}

    categories = tr["c9_cats"]
    angles = np.linspace(0, 2 * np.pi, len(categories), endpoint=False).tolist()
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
    ax1.set_title(tr["c9_title1"], pad=18, fontweight="bold")
    ax1.legend(loc="upper center", bbox_to_anchor=(0.5, -0.14), ncol=3, fontsize=8)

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
    ax2.set_xlabel(tr["c9_xlabel2"])
    ax2.set_ylabel(tr["c9_ylabel2"])
    ax2.set_title(tr["c9_title2"], pad=10, fontweight="bold")
    ax2.set_xlim(0, max(50.0, max_rss_val * 1.24))
    ax2.set_ylim(0, max(10.0, max_cpu_cost * 1.20))

    fig.tight_layout()
    out = out_dir / "09_radar_and_pareto.png"
    fig.savefig(out)
    plt.close(fig)
    return out


_PROFILE_ORDER = ("mendako-performance", "mendako-balanced", "mendako-low-memory")


def _ordered_profile_items(prof_servers: dict[str, Any]) -> list[tuple[str, dict[str, Any]]]:
    items = [(k, prof_servers[k]) for k in _PROFILE_ORDER if k in prof_servers]
    for k, v in prof_servers.items():
        if k not in _PROFILE_ORDER:
            items.append((k, v))
    return items


def _pct_delta_str(val: float, base: float) -> str:
    if base <= 0 or val <= 0:
        return "—"
    pct = ((val - base) / base) * 100.0
    return f"{pct:+.1f}%"


def _profile_comparison_rows(prof_servers: dict[str, Any], tr: dict[str, Any]) -> list[list[str]]:
    items = _ordered_profile_items(prof_servers)
    if not items:
        return []
    base_srv = prof_servers.get("mendako-performance") or items[0][1]
    base_cold = float((base_srv.get("cold") or {}).get("qps", 0) or 0)
    base_hot = float((base_srv.get("hot") or {}).get("qps", 0) or 0)
    base_peak_rss = float((base_srv.get("hot") or {}).get("peak_rss_mb", 0) or 0)
    is_base = lambda key, srv: srv is base_srv

    rows: list[list[str]] = []
    for key, srv in items:
        c = srv.get("cold") or {}
        h = srv.get("hot") or {}
        cq = float(c.get("qps", 0) or 0)
        hq = float(h.get("qps", 0) or 0)
        p99 = float(h.get("p99_ms", 0) or 0)
        idle_r = float(srv.get("idle_rss_mb", 0) or 0)
        peak_r = float(h.get("peak_rss_mb", 0) or 0)
        set_r = float(h.get("settled_rss_mb", 0) or 0)

        cold_cell = _fmt_int(cq) if is_base(key, srv) else f"{_fmt_int(cq)} ({_pct_delta_str(cq, base_cold)})"
        hot_cell = _fmt_int(hq) if is_base(key, srv) else f"{_fmt_int(hq)} ({_pct_delta_str(hq, base_hot)})"
        if is_base(key, srv):
            rss_delta = "base"
        elif base_peak_rss > 0 and peak_r > 0:
            diff_mb = peak_r - base_peak_rss
            rss_delta = f"{_pct_delta_str(peak_r, base_peak_rss)} ({diff_mb:+.0f} {tr['mb']})"
        else:
            rss_delta = "—"

        rows.append([
            str(srv.get("display_name") or key),
            cold_cell,
            hot_cell,
            f"{p99:.2f}",
            f"{h.get('avg_cpu_pct', 0):.1f}% / {h.get('peak_cpu_pct', 0):.1f}%",
            f"{idle_r:.0f} / {peak_r:.0f} / {set_r:.0f} {tr['mb']}",
            rss_delta,
        ])
    return rows


def plot_mendako_profiles(
    prof_servers: dict[str, Any],
    out_dir: Path,
    tr: dict[str, Any],
) -> Path | None:
    items = _ordered_profile_items(prof_servers)
    if not items:
        return None

    labels = [str(srv.get("display_name") or key).replace("Mendako (", "").rstrip(")") for key, srv in items]
    cold_qps = [float((srv.get("cold") or {}).get("qps", 0) or 0) for _, srv in items]
    hot_qps = [float((srv.get("hot") or {}).get("qps", 0) or 0) for _, srv in items]
    idle_rss = [float(srv.get("idle_rss_mb", 0) or 0) for _, srv in items]
    peak_rss = [float((srv.get("hot") or {}).get("peak_rss_mb", 0) or 0) for _, srv in items]
    set_rss = [float((srv.get("hot") or {}).get("settled_rss_mb", 0) or 0) for _, srv in items]

    base_srv = prof_servers.get("mendako-performance") or items[0][1]
    base_hot = float((base_srv.get("hot") or {}).get("qps", 0) or 0)
    base_peak = float((base_srv.get("hot") or {}).get("peak_rss_mb", 0) or 0)

    x = np.arange(len(items))
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(13.2, 5.2))

    w1 = 0.34
    b_cold = ax1.bar(x - w1 / 2, cold_qps, w1, label="Cold UDP", color="#0EA5E9", edgecolor="#0F172A", linewidth=0.7)
    b_hot = ax1.bar(x + w1 / 2, hot_qps, w1, label="Hot Zipf UDP", color="#16A34A", edgecolor="#0F172A", linewidth=0.7)
    for bar, val in zip(b_cold, cold_qps):
        ax1.text(bar.get_x() + bar.get_width() / 2, val, _fmt_int(val), ha="center", va="bottom", fontsize=7.8)
    for idx_b, (bar, val) in enumerate(zip(b_hot, hot_qps)):
        srv_i = items[idx_b][1]
        suffix = "" if srv_i is base_srv else f"\n({_pct_delta_str(val, base_hot)})"
        ax1.text(bar.get_x() + bar.get_width() / 2, val, f"{_fmt_int(val)}{suffix}", ha="center", va="bottom", fontsize=7.8, fontweight="bold")
    ax1.set_xticks(x)
    ax1.set_xticklabels(labels, fontweight="bold")
    ax1.set_ylabel(tr["rps"])
    ax1.set_title(tr["prof_title1"], pad=12, fontweight="bold")
    ax1.set_ylim(0, max([100.0] + hot_qps + cold_qps) * 1.22)
    ax1.legend(loc="upper right", fontsize=8.5)

    w2 = 0.25
    b_idle = ax2.bar(x - w2, idle_rss, w2, label="Idle RSS", color="#94A3B8", edgecolor="#0F172A", linewidth=0.7)
    b_peak = ax2.bar(x, peak_rss, w2, label="Peak RSS", color="#EA580C", edgecolor="#0F172A", linewidth=0.7)
    b_set = ax2.bar(x + w2, set_rss, w2, label="Settled RSS", color="#2563EB", edgecolor="#0F172A", linewidth=0.7)
    for bar, val in zip(b_idle, idle_rss):
        ax2.text(bar.get_x() + bar.get_width() / 2, val, f"{val:.0f}", ha="center", va="bottom", fontsize=7.6)
    for idx_b, (bar, val) in enumerate(zip(b_peak, peak_rss)):
        srv_i = items[idx_b][1]
        suffix = "" if srv_i is base_srv else f"\n({_pct_delta_str(val, base_peak)})"
        ax2.text(bar.get_x() + bar.get_width() / 2, val, f"{val:.0f}{suffix}", ha="center", va="bottom", fontsize=7.6, fontweight="bold")
    for bar, val in zip(b_set, set_rss):
        ax2.text(bar.get_x() + bar.get_width() / 2, val, f"{val:.0f}", ha="center", va="bottom", fontsize=7.6)
    ax2.set_xticks(x)
    ax2.set_xticklabels(labels, fontweight="bold")
    ax2.set_ylabel(tr["mb"])
    ax2.set_title(tr["prof_title2"], pad=12, fontweight="bold")
    ax2.set_ylim(0, max([50.0] + peak_rss) * 1.24)
    ax2.legend(loc="upper right", fontsize=8.5)

    fig.tight_layout()
    out = out_dir / "09b_mendako_profiles.png"
    fig.savefig(out)
    plt.close(fig)
    return out


_CANONICAL_SERVER_ORDER = ("mendako", "adguard", "technitium", "pihole", "coredns", "unbound")


def _format_cpu_short(host: dict[str, Any] | None) -> str:
    if not host:
        return "—"
    model = str(host.get("cpu_model") or "—")
    cores = host.get("cpu_cores_total") or "?"
    mhz = float(host.get("cpu_mhz") or 0)
    mhz_str = f" @ {mhz:.0f} MHz" if mhz > 0 else ""
    l3 = str(host.get("l3_cache") or "").strip()
    l3_str = f", L3 {l3}" if l3 else ""
    return f"{model} ({cores} vCPU{mhz_str}{l3_str})"


def _host_spec_rows(
    servers: dict[str, Any],
    meta: dict[str, Any],
    tr: dict[str, Any],
    profiles_summary: dict[str, Any] | None = None,
) -> list[list[str]]:
    """Build hardware & CPU specification rows for each pass runner or server."""
    rows: list[list[str]] = []
    default_host = meta.get("host") or {}

    def format_row(label: str, h: dict[str, Any], scpu: Any) -> list[str]:
        cpu_model = str(h.get("cpu_model") or "—")
        cores = h.get("cpu_cores_total") or "?"
        mhz = float(h.get("cpu_mhz") or 0)
        l3 = str(h.get("l3_cache") or "—")
        core_spec = f"{cores} vCPU" + (f" / {mhz:.0f} MHz" if mhz > 0 else "") + (f" / {l3}" if l3 and l3 != "—" else "")
        isa = ", ".join(h.get("cpu_flags_isa") or []) or "—"
        hv = str(h.get("hypervisor") or "—")
        isa_hv = f"{isa} / {hv}"
        ram = float(h.get("ram_total_gb") or 0)
        ram_str = f"{ram:.1f} {tr['host_ram']}" if ram > 0 else "—"
        os_str = str(h.get("os") or "—")
        hostname = str(h.get("hostname") or "—")
        return [
            label,
            cpu_model,
            f"{core_spec} (pin {scpu})",
            isa_hv,
            f"{ram_str}, {os_str} ({hostname})",
        ]

    pass_hosts = meta.get("pass_hosts") or []
    if pass_hosts:
        for ph in pass_hosts:
            h = ph.get("host") or default_host
            if h:
                rows.append(
                    format_row(
                        f"Pass #{ph.get('pass_index', '?')}",
                        h,
                        ph.get("server_cpus") or meta.get("server_cpus") or "?",
                    )
                )
    else:
        for key, srv in servers.items():
            h = srv.get("host") or default_host
            if h:
                rows.append(
                    format_row(
                        str(srv.get("display_name") or key),
                        h,
                        srv.get("server_cpus") or meta.get("server_cpus") or "?",
                    )
                )

    prof_meta = (profiles_summary or {}).get("meta") or {}
    prof_pass_hosts = prof_meta.get("pass_hosts") or []
    if prof_pass_hosts:
        for ph in prof_pass_hosts:
            h = ph.get("host") or prof_meta.get("host") or default_host
            if h:
                rows.append(
                    format_row(
                        f"Profiles Pass #{ph.get('pass_index', '?')}",
                        h,
                        ph.get("server_cpus") or prof_meta.get("server_cpus") or "?",
                    )
                )
    elif not pass_hosts:
        prof_meta_host = prof_meta.get("host") or default_host
        for key, srv in _ordered_profile_items((profiles_summary or {}).get("servers") or {}):
            h = srv.get("host") or prof_meta_host
            if h:
                rows.append(
                    format_row(
                        str(srv.get("display_name") or key),
                        h,
                        srv.get("server_cpus") or prof_meta.get("server_cpus") or "?",
                    )
                )

    return rows


def _individual_pass_sections(servers: dict[str, Any], meta: dict[str, Any], tr: dict[str, Any]) -> list[tuple[str, str, list[list[str]], str]]:
    """Return per-server (title, cpu_line, pass_rows, transports_line) for detailed reporting."""
    sections: list[tuple[str, str, list[list[str]], str]] = []
    default_host = meta.get("host") or {}
    for key, srv in servers.items():
        passes = srv.get("passes") or []
        if not passes:
            continue
        pass_cpu_parts: list[str] = []
        distinct_models: set[str] = set()
        for p in passes:
            ph = p.get("host") or srv.get("host") or default_host
            if ph:
                distinct_models.add(str(ph.get("cpu_model") or ""))
                pass_cpu_parts.append(f"#{p.get('pass_index', '?')}: {_format_cpu_short(ph)}")
        if len(distinct_models) > 1 and pass_cpu_parts:
            cpu_line = f"{tr['indiv_cpu']}: " + " | ".join(pass_cpu_parts)
        else:
            host = (passes[0].get("host") if passes else None) or srv.get("host") or default_host
            cpu_line = f"{tr['indiv_cpu']}: {_format_cpu_short(host)} | pin={srv.get('server_cpus') or meta.get('server_cpus', '?')}"
        rows: list[list[str]] = []
        for p in passes:
            pc = p.get("cold") or {}
            ph = p.get("hot") or {}
            rows.append([
                f"#{p.get('pass_index', '?')}",
                _fmt_int(float(pc.get("qps", 0) or 0)),
                _fmt_int(float(ph.get("qps", 0) or 0)),
                f"{float(ph.get('p50_ms', 0) or 0):.2f}",
                f"{float(ph.get('p99_ms', 0) or 0):.2f}",
                f"{float(ph.get('valid_success_pct', 0) or 0):.1f}%",
                f"{float(ph.get('avg_cpu_pct', 0) or 0):.1f}% / {float(ph.get('peak_cpu_pct', 0) or 0):.1f}%",
                f"{float(ph.get('peak_rss_mb', 0) or 0):.1f} / {float(ph.get('settled_rss_mb', 0) or 0):.1f}",
            ])
        t_map = srv.get("transports") or {}
        tr_parts = [
            f"{TRANSPORT_LABELS[pr]}={_fmt_int(float(t_map[pr].get('qps', 0) or 0))} rps (p99 {float(t_map[pr].get('p99_ms', 0) or 0):.1f} {tr['ms']})"
            for pr in TRANSPORT_ORDER
            if pr in t_map
        ]
        tr_line = " | ".join(tr_parts) if tr_parts else "—"
        sections.append((str(srv.get("display_name") or key), cpu_line, rows, tr_line))
    return sections


def _format_host_lines(meta: dict[str, Any], tr: dict[str, Any], servers: dict[str, Any] | None = None) -> list[str]:
    host = meta.get("host") or {}
    pass_hosts = meta.get("pass_hosts") or []
    if pass_hosts:
        unique_cpus = {
            str((ph.get("host") or {}).get("cpu_model") or "")
            for ph in pass_hosts
            if (ph.get("host") or {}).get("cpu_model")
        }
        if len(unique_cpus) > 1:
            return [f"{tr['host_hdr']}: {tr['host_multi_cpu'].format(n=len(unique_cpus))}"]
    if servers:
        unique_cpus = {
            str((srv.get("host") or {}).get("cpu_model") or "")
            for srv in servers.values()
            if (srv.get("host") or {}).get("cpu_model")
        }
        if len(unique_cpus) > 1:
            return [f"{tr['host_hdr']}: {tr['host_multi_cpu'].format(n=len(unique_cpus))}"]
    if not host and servers:
        first_srv = next(iter(servers.values()), {})
        host = first_srv.get("host") or {}
    if not host:
        return []
    cpu_model = str(host.get("cpu_model") or "—")
    cores = host.get("cpu_cores_total") or "?"
    mhz = float(host.get("cpu_mhz") or 0)
    mhz_str = f", {mhz:.0f} MHz" if mhz > 0 else ""
    l3 = str(host.get("l3_cache") or "").strip()
    l3_str = f", L3 {l3}" if l3 else ""
    ram = host.get("ram_total_gb")
    ram_str = f"{ram:.1f} {tr['host_ram']}" if ram else "RAM —"
    os_name = str(host.get("os") or "—")
    kernel = str(host.get("kernel") or "—")
    arch = str(host.get("arch") or "—")
    dotnet = str(host.get("dotnet_version") or "").strip()
    line1 = f"{tr['host_hdr']} ({arch}): CPU {cpu_model} ({cores} vCPU{mhz_str}{l3_str}), {ram_str}"
    line2 = f"{tr['host_os']}: {os_name} ({tr['host_kernel']} {kernel})" + (f"   |   .NET: {dotnet}" if dotnet else "")
    return [line1, line2]


def _gc_diag_rows(
    gc_analysis: dict[str, Any],
) -> tuple[list[list[str]], list[list[str]], list[list[str]], list[list[str]]]:
    trace_info = gc_analysis.get("dotnet_trace", {}) or {}
    cpu_info = gc_analysis.get("cpu_profile", {}) or {}
    counters_info = gc_analysis.get("dotnet_counters", {}) or {}
    stack_info = gc_analysis.get("dotnet_stack", {}) or {}
    gcdump_info = gc_analysis.get("dotnet_gcdump", {}) or {}
    dump_info = gc_analysis.get("dotnet_dump", {}) or {}
    load_info = gc_analysis.get("load", {}) or {}
    passes = int(gc_analysis.get("repeats") or gc_analysis.get("passes_count") or 1)

    counters_map = counters_info.get("counters") or {}
    tool_rows = [
        [
            "dotnet-counters",
            f"{counters_info.get('file') or 'none'} ({len(counters_map)} metrics)",
            f"passes={passes}, System.Runtime live monitoring under {load_info.get('qps', 0):,.0f} RPS",
        ],
        [
            "dotnet-trace",
            f"gc={trace_info.get('size_mb', 0):.2f} MB, cpu={cpu_info.get('size_mb', 0):.2f} MB",
            f"gc-collect + {cpu_info.get('profile') or 'dotnet-sampled-thread-time'} ({gc_analysis.get('trace_duration_s', 0)}s, p99={load_info.get('p99_ms', 0):.2f} ms)",
        ],
        [
            "dotnet-stack",
            f"{stack_info.get('file') or 'none'}",
            "captured live managed thread call stacks" if stack_info.get("captured") else "not captured",
        ],
        [
            "dotnet-gcdump",
            f"{gcdump_info.get('file') or 'none'} ({gcdump_info.get('size_mb', 0):.2f} MB)",
            f"live={gcdump_info.get('total_mb', 0):.2f} MB, objects={gcdump_info.get('total_objects', 0):,}",
        ],
        [
            "dotnet-dump",
            f"eeheap+dumpheap+gcroot ({dump_info.get('dump_size_mb', 0):.1f} MB)",
            f"GC Heap={dump_info.get('gc_heap_mb', 0):.2f} MB (Gen0={dump_info.get('gen0_mb', 0):.2f}, Gen1={dump_info.get('gen1_mb', 0):.2f}, Gen2={dump_info.get('gen2_mb', 0):.2f}, LOH={dump_info.get('loh_mb', 0):.2f}, POH={dump_info.get('poh_mb', 0):.2f}), threads={dump_info.get('thread_count', 0)}",
        ],
    ]

    counter_rows: list[list[str]] = []
    for k, entry in sorted(counters_map.items()):
        m_val = float(entry.get("mean", 0.0))
        s_val = float(entry.get("mean_std", 0.0))
        mx_val = float(entry.get("max", 0.0))
        lst_val = float(entry.get("last", 0.0))
        unit = str(entry.get("unit") or "")
        if "allocation rate" in k or "alloc-rate" in k or "total_allocated" in k or unit == "By / 1 sec":
            m_val /= 1024.0 * 1024.0
            s_val /= 1024.0 * 1024.0
            mx_val /= 1024.0 * 1024.0
            lst_val /= 1024.0 * 1024.0
            unit = "MB / sec"
        elif unit == "By":
            m_val /= 1024.0 * 1024.0
            s_val /= 1024.0 * 1024.0
            mx_val /= 1024.0 * 1024.0
            lst_val /= 1024.0 * 1024.0
            unit = "MB"
        counter_rows.append([
            str(entry.get("display_name") or k),
            f"{m_val:,.2f} ± {s_val:.2f}",
            f"{mx_val:,.2f} / {lst_val:,.2f}",
            unit or "—",
        ])

    consumption = gc_analysis.get("consumption_report") or []
    if consumption:
        type_rows = [
            [
                t["type"],
                f"{int(t.get('count', 0)):,}",
                f"{t.get('mb', 0):.3f} ({t.get('pct_of_live_heap', 0):.1f}%)",
                str(t.get("where_used") or "—"),
            ]
            for t in consumption[:50]
        ]
    else:
        top_types = (gcdump_info.get("top_types") or dump_info.get("dumpheap_top_types") or [])[:50]
        total_b = max(1, int(gcdump_info.get("total_bytes") or dump_info.get("gc_heap_bytes") or 1))
        type_rows = [
            [
                t["type"],
                f"{int(t.get('count', 0)):,}",
                f"{t.get('mb', 0):.3f} ({(int(t.get('bytes', 0)) / total_b) * 100.0:.1f}%)",
                "—",
            ]
            for t in top_types
        ]

    cpu_exc = (cpu_info.get("top_exclusive") or [])[:50]
    cpu_rows = []
    for i, row in enumerate(cpu_exc, start=1):
        exc_s = int(row.get("exclusive_samples", 0))
        inc_s = int(row.get("inclusive_samples", 0))
        samples_str = f"{exc_s:,} / {inc_s:,}" if (exc_s > 0 or inc_s > 0) else "—"
        cpu_rows.append([
            str(row.get("rank", i)),
            str(row.get("function", "")),
            f"{float(row.get('exclusive_pct', 0)):.2f}%",
            f"{float(row.get('inclusive_pct', 0)):.2f}%",
            samples_str,
        ])
    return tool_rows, counter_rows, type_rows, cpu_rows


def _relative_comparison_rows(servers: dict[str, Any]) -> tuple[str, list[list[str]]]:
    """Compare baseline server (Mendako if present) against each competitor across protocols."""
    if len(servers) < 2:
        return "", []
    base_key = "mendako" if "mendako" in servers else next(iter(servers))
    base = servers[base_key]
    base_name = str(base.get("display_name") or base_key)

    def fmt_ratio(b_val: float, c_val: float) -> str:
        if b_val <= 0 or c_val <= 0:
            return "—"
        ratio = b_val / c_val
        pct = (ratio - 1.0) * 100.0
        return f"×{ratio:.2f}\n({pct:+.1f}%)"

    def rps_per_cpu(srv: dict[str, Any]) -> float:
        h = srv.get("hot") or {}
        qps = float(h.get("qps", 0) or 0)
        cpu = float(h.get("avg_cpu_pct", 0) or 0)
        return (qps / cpu) if (qps > 0 and cpu > 0) else 0.0

    b_cold = float((base.get("cold") or {}).get("qps", 0) or 0)
    b_hot = float((base.get("hot") or {}).get("qps", 0) or 0)
    b_tr = base.get("transports") or {}
    b_eff = rps_per_cpu(base)

    rows: list[list[str]] = []
    for key, comp in servers.items():
        if key == base_key:
            continue
        c_cold = float((comp.get("cold") or {}).get("qps", 0) or 0)
        c_hot = float((comp.get("hot") or {}).get("qps", 0) or 0)
        c_tr = comp.get("transports") or {}
        c_eff = rps_per_cpu(comp)
        row = [
            str(comp.get("display_name") or key),
            fmt_ratio(b_cold, c_cold),
            fmt_ratio(b_hot, c_hot),
        ]
        for proto in TRANSPORT_ORDER:
            bq = float((b_tr.get(proto) or {}).get("qps", 0) or 0)
            cq = float((c_tr.get(proto) or {}).get("qps", 0) or 0)
            row.append(fmt_ratio(bq, cq))
        row.append(fmt_ratio(b_eff, c_eff))
        rows.append(row)
    return base_name, rows


def write_markdown_report(
    summary: dict[str, Any],
    out_path: Path,
    tr: dict[str, Any],
    gc_analysis: dict[str, Any] | None = None,
    profiles_summary: dict[str, Any] | None = None,
) -> None:
    meta = summary.get("meta", {})
    servers = summary.get("servers", {})
    host_lines = _format_host_lines(meta, tr, servers=servers)
    lines = [
        tr["md_title"],
        "",
        tr["md_meta1"].format(
            preset=meta.get("preset", "?"), repeats=meta.get("repeats", "?"),
            cool=meta.get("cooldown_secs", "?"), delay=meta.get("upstream_delay_ms", "?"),
        ),
        tr["md_meta2"].format(
            scpu=meta.get("server_cpus", "?"), lcpu=meta.get("load_cpus", "?"),
            ts=meta.get("timestamp_utc", "?"),
        ),
    ]
    for hl in host_lines:
        lines.append(f"- **{hl.split(':', 1)[0]}**: {hl.split(':', 1)[1].strip()}")
    host_rows = _host_spec_rows(servers, meta, tr, profiles_summary=profiles_summary)
    if host_rows:
        lines.extend(["", f"## {tr['s_hosts']}", "", "| " + " | ".join(tr["h_hosts"]) + " |", "| --- | --- | --- | --- | --- |"])
        for row in host_rows:
            lines.append("| " + " | ".join(row) + " |")
    if servers:
        lines.extend(["", f"## {tr['s1']}", "", "| " + " | ".join(tr["h1"]) + " |", "| --- | ---: | ---: | ---: | ---: | ---: | ---: |"])
        for srv in servers.values():
            c, h = srv.get("cold", {}), srv.get("hot", {})
            cq, hq = float(c.get("qps", 0)), float(h.get("qps", 0))
            sp = (hq / cq) if cq > 0 else 0.0
            lines.append(
                f"| {srv['display_name']} | {cq:,.0f} ± {c.get('qps_std', 0):,.0f} | {c.get('valid_success_pct', 0):.1f}% "
                f"| {hq:,.0f} ± {h.get('qps_std', 0):,.0f} | {h.get('valid_success_pct', 0):.1f}% "
                f"| {h.get('cache_hit_ratio_pct', 0):.1f}% | ×{sp:.2f} |"
            )

        lines.extend(["", f"## {tr['s2']}", "", "| " + " | ".join(tr["h2"]) + " |", "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"])
        for srv in servers.values():
            h = srv.get("hot", {})
            lines.append(
                f"| {srv['display_name']} | {h.get('p50_ms', 0):.2f} | {h.get('p75_ms', 0):.2f} "
                f"| {h.get('p95_ms', 0):.2f} | {h.get('p99_ms', 0):.2f} | {h.get('p999_ms', 0):.2f} "
                f"| {h.get('mean_ms', 0):.2f} ± {h.get('std_ms', 0):.2f} | {h.get('error_rate_pct', 0):.2f}% |"
            )

        lines.extend(["", f"## {tr['s4']}", "", "| " + " | ".join(tr["h4"]) + " |", "| --- | ---: | ---: | ---: | ---: | ---: | ---: |"])
        for srv in servers.values():
            h = srv.get("hot", {})
            lines.append(
                f"| {srv['display_name']} | {h.get('avg_cpu_pct', 0):.1f}% / {h.get('peak_cpu_pct', 0):.1f}% "
                f"| {h.get('cpu_user_pct', 0):.0f}% / {h.get('cpu_sys_pct', 0):.0f}% "
                f"| {srv.get('idle_rss_mb', 0):.1f} / {h.get('peak_rss_mb', 0):.1f} / {h.get('settled_rss_mb', 0):.1f} "
                f"| {h.get('rss_alloc_rate_mb_s', 0):.2f} / {h.get('rss_cleanup_rate_mb_s', 0):.2f} "
                f"| {h.get('minflt_per_s', 0):,.0f} | {h.get('max_threads', 0):.0f} |"
            )

    mendako = servers.get("mendako")
    if gc_analysis:
        tool_rows, counter_rows, type_rows, cpu_rows = _gc_diag_rows(gc_analysis)
        lines.extend(["", f"## {tr['s5_diag']}", "", "| " + " | ".join(tr["h5_diag"]) + " |", "| --- | --- | --- |"])
        for row in tool_rows:
            lines.append(f"| {row[0]} | {row[1]} | {row[2]} |")
        if counter_rows:
            lines.extend(["", f"### {tr['s5_counters']}", "", "| " + " | ".join(tr["h5_counters"]) + " |", "| --- | ---: | ---: | --- |"])
            for row in counter_rows:
                lines.append(f"| {row[0]} | {row[1]} | {row[2]} | {row[3]} |")
        if type_rows:
            lines.extend(["", f"### {tr['s5_sub']}", "", "| " + " | ".join(tr["h5_types"]) + " |", "| --- | ---: | ---: | --- |"])
            for row in type_rows:
                lines.append(f"| `{row[0]}` | {row[1]} | {row[2]} | {row[3]} |")
        if cpu_rows:
            lines.extend(["", f"### {tr['s5_cpu']}", "", "| " + " | ".join(tr["h5_cpu"]) + " |", "| ---: | --- | ---: | ---: | ---: |"])
            for row in cpu_rows:
                lines.append(f"| {row[0]} | `{row[1]}` | {row[2]} | {row[3]} | {row[4]} |")
    elif mendako and "dotnet_alloc_rate_mb_s" in mendako.get("hot", {}):
        lines.extend(["", f"## {tr['s5']}", "", "| " + " | ".join(tr["h5"]) + " |", "| --- | ---: | ---: | ---: | ---: | ---: | ---: |"])
        rows_src = [("Cold UDP", mendako.get("cold", {})), ("Hot UDP", mendako.get("hot", {}))]
        for proto in TRANSPORT_ORDER:
            if proto in mendako.get("transports", {}):
                rows_src.append((TRANSPORT_LABELS[proto], mendako["transports"][proto]))
        for label, d in rows_src:
            if "dotnet_alloc_rate_mb_s" not in d:
                continue
            lines.append(
                f"| {label} | {d.get('dotnet_alloc_rate_mb_s', 0):.2f} | {d.get('dotnet_gc_cleanup_rate_mb_s', 0):.2f} "
                f"| {d.get('dotnet_gc_heap_mb', 0):.1f} | {d.get('dotnet_loh_mb', 0):.1f} "
                f"| {d.get('dotnet_gen0_gc_per_s', 0):.1f} / {d.get('dotnet_gen1_gc_per_s', 0):.1f} / {d.get('dotnet_gen2_gc_per_s', 0):.1f} "
                f"| {d.get('dotnet_time_in_gc_pct', 0):.2f}% |"
            )

    if servers:
        lines.extend(["", f"## {tr['s3']}", "", "| Server | UDP | TCP | DoT | DoH | DoQ |", "| --- | ---: | ---: | ---: | ---: | ---: |"])
        for srv in servers.values():
            t_map = srv.get("transports", {})
            cells = [
                f"{t_map[p].get('qps', 0):,.0f} / {t_map[p].get('p99_ms', 0):.1f} {tr['ms']}" if p in t_map else "—"
                for p in TRANSPORT_ORDER
            ]
            lines.append(f"| {srv['display_name']} | " + " | ".join(cells) + " |")

        base_name, rel_rows = _relative_comparison_rows(servers)
        if rel_rows:
            lines.extend([
                "",
                f"### {tr['s_rel'].format(base=base_name)}",
                "",
                "| " + " | ".join(tr["h_rel"]) + " |",
                "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
            ])
            for row in rel_rows:
                md_cells = [c.replace("\n", " ") for c in row]
                lines.append("| " + " | ".join(md_cells) + " |")

    prof_rows = _profile_comparison_rows((profiles_summary or {}).get("servers") or {}, tr)
    if prof_rows:
        lines.extend([
            "",
            f"## {tr['s_prof']}",
            "",
            "| " + " | ".join(tr["h_prof"]) + " |",
            "| --- | ---: | ---: | ---: | ---: | ---: | ---: |",
        ])
        for row in prof_rows:
            lines.append("| " + " | ".join(row) + " |")

    indiv_sections = _individual_pass_sections(servers, meta, tr)
    if indiv_sections:
        lines.extend(["", f"## {tr['s_indiv']}"])
        for srv_title, cpu_line, pass_rows, tr_line in indiv_sections:
            lines.extend([
                "",
                f"### {srv_title}",
                "",
                f"- **{cpu_line}**",
                f"- **Transports**: {tr_line}",
                "",
                "| " + " | ".join(tr["h_indiv"]) + " |",
                "| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
            ])
            for row in pass_rows:
                lines.append("| " + " | ".join(row) + " |")

    out_path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def _find_dejavu_fonts() -> tuple[Path, Path, Path]:
    ttf_dir = Path(matplotlib.get_data_path()) / "fonts" / "ttf"
    reg = ttf_dir / "DejaVuSans.ttf"
    bold = ttf_dir / "DejaVuSans-Bold.ttf"
    ital = ttf_dir / "DejaVuSans-Oblique.ttf"
    return reg, (bold if bold.exists() else reg), (ital if ital.exists() else reg)


def write_pdf_report(
    summary: dict[str, Any],
    chart_entries: list[tuple[Path, str]],
    out_path: Path,
    tr: dict[str, Any],
    gc_analysis: dict[str, Any] | None = None,
    profiles_summary: dict[str, Any] | None = None,
) -> Path | None:
    try:
        from fpdf import FPDF
        from PIL import Image
    except ImportError:
        print("fpdf2 or Pillow missing; skipping PDF generation")
        return None

    reg_ttf, bold_ttf, ital_ttf = _find_dejavu_fonts()
    if not reg_ttf.exists():
        print(f"DejaVuSans.ttf not found at {reg_ttf}; skipping PDF generation")
        return None

    meta = summary.get("meta", {})
    servers = summary.get("servers", {})

    class BenchmarkReportPDF(FPDF):
        def header(self) -> None:
            if self.page_no() == 1:
                return
            self.set_font("DejaVu", "", 8)
            self.set_text_color(100, 116, 139)
            self.cell(0, 6, tr["pdf_header"], align="L")
            self.ln(4)
            self.set_draw_color(226, 232, 240)
            self.line(12, self.get_y(), 198, self.get_y())
            self.ln(3)

        def footer(self) -> None:
            self.set_y(-12)
            self.set_font("DejaVu", "", 8)
            self.set_text_color(100, 116, 139)
            self.cell(0, 8, tr["pdf_page"].format(n=self.page_no(), nb="{nb}"), align="C")

    pdf = BenchmarkReportPDF(orientation="P", unit="mm", format="A4")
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
        pdf.set_fill_color(241, 245, 249)
        pdf.set_draw_color(203, 213, 225)
        pdf.set_text_color(15, 23, 42)
        pdf.set_font("DejaVu", "B", 7.8)
        for h_txt, cw, al in zip(headers, col_widths, aligns):
            pdf.cell(cw, 7.0, h_txt, border=1, align=al, fill=True)
        pdf.ln()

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

    def draw_wrapped_table(
        headers: list[str],
        rows: list[list[str]],
        col_widths: list[float],
        aligns: list[str],
        font_size: float = 7.1,
    ) -> None:
        line_h = 4.2

        def render_header() -> None:
            pdf.set_fill_color(241, 245, 249)
            pdf.set_draw_color(203, 213, 225)
            pdf.set_text_color(15, 23, 42)
            pdf.set_font("DejaVu", "B", font_size)
            h_lines = [
                len(pdf.multi_cell(cw - 1.6, line_h, h_txt, dry_run=True, output="LINES"))
                for h_txt, cw in zip(headers, col_widths)
            ]
            hdr_h = max(1, max(h_lines)) * line_h + 2.0
            if pdf.get_y() + hdr_h > 278:
                pdf.add_page()
            y0 = pdf.get_y()
            x0 = pdf.l_margin
            for h_txt, cw, al in zip(headers, col_widths, aligns):
                pdf.rect(x0, y0, cw, hdr_h, style="DF")
                pdf.set_xy(x0 + 0.8, y0 + 1.0)
                pdf.multi_cell(cw - 1.6, line_h, h_txt, border=0, align=al)
                x0 += cw
            pdf.set_xy(pdf.l_margin, y0 + hdr_h)

        if pdf.get_y() + 18 > 278:
            pdf.add_page()
        render_header()

        for r_idx, row in enumerate(rows):
            pdf.set_font("DejaVu", "", font_size)
            wrapped = [
                pdf.multi_cell(cw - 1.6, line_h, str(cell_txt), dry_run=True, output="LINES")
                for cell_txt, cw in zip(row, col_widths)
            ]
            row_h = max(1, max(len(w) for w in wrapped)) * line_h + 1.8
            if pdf.get_y() + row_h > 280:
                pdf.add_page()
                render_header()
                pdf.set_font("DejaVu", "", font_size)

            fill = r_idx % 2 == 1
            pdf.set_fill_color(248, 250, 252) if fill else pdf.set_fill_color(255, 255, 255)
            pdf.set_draw_color(203, 213, 225)
            pdf.set_text_color(30, 41, 59)
            y0 = pdf.get_y()
            x0 = pdf.l_margin
            for cell_txt, cw, al in zip(row, col_widths, aligns):
                pdf.rect(x0, y0, cw, row_h, style="DF")
                pdf.set_xy(x0 + 0.8, y0 + 0.9)
                pdf.multi_cell(cw - 1.6, line_h, str(cell_txt), border=0, align=al)
                x0 += cw
            pdf.set_xy(pdf.l_margin, y0 + row_h)
        pdf.ln(2)

    pdf.add_page()
    pdf.set_font("DejaVu", "B", 16)
    pdf.set_text_color(15, 23, 42)
    pdf.cell(0, 9, tr["pdf_title"], new_x="LMARGIN", new_y="NEXT")
    pdf.set_font("DejaVu", "", 9.5)
    pdf.set_text_color(71, 85, 105)
    pdf.cell(0, 6, tr["pdf_subtitle"], new_x="LMARGIN", new_y="NEXT")
    pdf.ln(2)

    pdf.set_fill_color(248, 250, 252)
    pdf.set_draw_color(203, 213, 225)
    meta_lines = [
        tr["meta_line1"].format(
            preset=meta.get("preset", "?"), repeats=meta.get("repeats", "?"),
            cool=meta.get("cooldown_secs", "?"), delay=meta.get("upstream_delay_ms", "?"),
        ),
        tr["meta_line2"].format(
            scpu=meta.get("server_cpus", "?"), lcpu=meta.get("load_cpus", "?"),
            ts=meta.get("timestamp_utc", "?"),
        ),
    ] + _format_host_lines(meta, tr, servers=servers)
    pdf.set_font("DejaVu", "", 8.0)
    pdf.set_text_color(30, 41, 59)
    for ml in meta_lines:
        pdf.multi_cell(0, 5.2, ml, border=1, fill=True, new_x="LMARGIN", new_y="NEXT")
    pdf.ln(2)

    host_rows = _host_spec_rows(servers, meta, tr, profiles_summary=profiles_summary)
    if host_rows:
        section_title(tr["s_hosts"])
        draw_wrapped_table(tr["h_hosts"], host_rows, [28, 48, 36, 32, 42], ["L", "L", "L", "L", "L"], font_size=6.7)

    if servers:
        section_title(tr["s1"])
        t1_rows = []
        for srv in servers.values():
            c, h = srv.get("cold", {}), srv.get("hot", {})
            cq, hq = float(c.get("qps", 0)), float(h.get("qps", 0))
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
        draw_table(tr["h1"], t1_rows, [32, 34, 21, 36, 21, 22, 20], ["L", "R", "R", "R", "R", "R", "R"])

        section_title(tr["s2"])
        t2_rows = []
        for srv in servers.values():
            h = srv.get("hot", {})
            t2_rows.append([
                srv["display_name"],
                f"{h.get('p50_ms', 0):.2f}", f"{h.get('p75_ms', 0):.2f}", f"{h.get('p95_ms', 0):.2f}",
                f"{h.get('p99_ms', 0):.2f}", f"{h.get('p999_ms', 0):.2f}",
                f"{h.get('mean_ms', 0):.2f} ± {h.get('std_ms', 0):.2f}", f"{h.get('error_rate_pct', 0):.2f}%",
            ])
        draw_table(tr["h2"], t2_rows, [34, 18, 18, 18, 18, 20, 40, 20], ["L", "R", "R", "R", "R", "R", "R", "R"])

        section_title(tr["s3"])
        t3_rows = []
        for srv in servers.values():
            t_map = srv.get("transports", {})
            row = [srv["display_name"]] + [
                f"{_fmt_int(t_map[p].get('qps', 0))} / {t_map[p].get('p99_ms', 0):.1f}" if p in t_map else "—"
                for p in TRANSPORT_ORDER
            ]
            t3_rows.append(row)
        draw_table([tr["h1"][0], "UDP", "TCP", "DoT", "DoH", "DoQ"], t3_rows, [36, 30, 30, 30, 30, 30], ["L", "R", "R", "R", "R", "R"])

        base_name, rel_rows = _relative_comparison_rows(servers)
        if rel_rows:
            pdf.set_font("DejaVu", "B", 9.5)
            pdf.set_text_color(30, 41, 59)
            if pdf.get_y() > 268:
                pdf.add_page()
            pdf.cell(0, 6.5, tr["s_rel"].format(base=base_name), new_x="LMARGIN", new_y="NEXT")
            pdf.ln(1)
            draw_wrapped_table(
                tr["h_rel"],
                rel_rows,
                [30, 20, 20, 19, 19, 19, 19, 19, 21],
                ["L", "R", "R", "R", "R", "R", "R", "R", "R"],
                font_size=6.8,
            )

        section_title(tr["s4"])
        t4_rows = []
        for srv in servers.values():
            h = srv.get("hot", {})
            t4_rows.append([
                srv["display_name"],
                f"{h.get('avg_cpu_pct', 0):.1f}% / {h.get('peak_cpu_pct', 0):.1f}%",
                f"{h.get('cpu_user_pct', 0):.0f}% / {h.get('cpu_sys_pct', 0):.0f}%",
                f"{srv.get('idle_rss_mb', 0):.0f} / {h.get('peak_rss_mb', 0):.0f} / {h.get('settled_rss_mb', 0):.0f}",
                f"{h.get('rss_alloc_rate_mb_s', 0):.2f} / {h.get('rss_cleanup_rate_mb_s', 0):.2f}",
                _fmt_int(h.get("minflt_per_s", 0)),
                f"{h.get('max_threads', 0):.0f}",
            ])
        draw_table(tr["h4"], t4_rows, [30, 27, 25, 38, 30, 20, 16], ["L", "R", "R", "R", "R", "R", "R"])

    mendako = servers.get("mendako")
    if gc_analysis:
        section_title(tr["s5_diag"])
        tool_rows, counter_rows, type_rows, cpu_rows = _gc_diag_rows(gc_analysis)
        draw_wrapped_table(tr["h5_diag"], tool_rows, [26, 42, 118], ["L", "L", "L"], font_size=7.3)
        if counter_rows:
            pdf.set_font("DejaVu", "B", 9.5)
            pdf.set_text_color(30, 41, 59)
            if pdf.get_y() > 268:
                pdf.add_page()
            pdf.cell(0, 6.5, tr["s5_counters"], new_x="LMARGIN", new_y="NEXT")
            pdf.ln(1)
            draw_wrapped_table(tr["h5_counters"], counter_rows, [72, 42, 42, 30], ["L", "R", "R", "L"], font_size=7.0)
        if type_rows:
            pdf.set_font("DejaVu", "B", 9.5)
            pdf.set_text_color(30, 41, 59)
            if pdf.get_y() > 268:
                pdf.add_page()
            pdf.cell(0, 6.5, tr["s5_sub"], new_x="LMARGIN", new_y="NEXT")
            pdf.ln(1)
            draw_wrapped_table(tr["h5_types"], type_rows, [52, 20, 30, 84], ["L", "R", "R", "L"], font_size=6.8)
        if cpu_rows:
            pdf.set_font("DejaVu", "B", 9.5)
            pdf.set_text_color(30, 41, 59)
            if pdf.get_y() > 268:
                pdf.add_page()
            pdf.cell(0, 6.5, tr["s5_cpu"], new_x="LMARGIN", new_y="NEXT")
            pdf.ln(1)
            draw_wrapped_table(tr["h5_cpu"], cpu_rows, [10, 96, 24, 24, 32], ["R", "L", "R", "R", "R"], font_size=6.8)

    elif mendako and "dotnet_alloc_rate_mb_s" in mendako.get("hot", {}):
        section_title(tr["s5"])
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
        draw_table(tr["h5"], t5_rows, [26, 26, 28, 22, 22, 40, 22], ["L", "R", "R", "R", "R", "R", "R"])

    prof_rows = _profile_comparison_rows((profiles_summary or {}).get("servers") or {}, tr)
    if prof_rows:
        section_title(tr["s_prof"])
        draw_table(tr["h_prof"], prof_rows, [34, 24, 26, 18, 22, 34, 28], ["L", "R", "R", "R", "R", "R", "R"])

    indiv_sections = _individual_pass_sections(servers, meta, tr)
    if indiv_sections:
        section_title(tr["s_indiv"])
        for srv_title, cpu_line, pass_rows, tr_line in indiv_sections:
            if pdf.get_y() > 250:
                pdf.add_page()
            pdf.set_font("DejaVu", "B", 9.5)
            pdf.set_text_color(15, 23, 42)
            pdf.cell(0, 6.0, srv_title, new_x="LMARGIN", new_y="NEXT")
            pdf.set_font("DejaVu", "", 7.5)
            pdf.set_text_color(71, 85, 105)
            pdf.multi_cell(0, 4.3, f"{cpu_line}\n{tr_line}", new_x="LMARGIN", new_y="NEXT")
            pdf.ln(1)
            draw_table(tr["h_indiv"], pass_rows, [14, 22, 22, 18, 18, 18, 36, 38], ["R", "R", "R", "R", "R", "R", "R", "R"])

    pdf.add_page()
    section_title(tr["s6"])
    usable_w = 186.0
    for idx, (img_path, caption) in enumerate(chart_entries, start=1):
        if not img_path.exists():
            continue
        with Image.open(img_path) as im:
            iw, ih = im.size
        disp_w = usable_w
        disp_h = disp_w * (ih / max(1, iw))
        max_h = 142.0 if ("02b_" in img_path.name or "05_" in img_path.name) else 112.0
        if disp_h > max_h:
            disp_h = max_h
            disp_w = disp_h * (iw / max(1, ih))

        if pdf.get_y() + disp_h + 12.0 > 280.0:
            pdf.add_page()

        x_left = (210.0 - disp_w) / 2.0
        pdf.image(str(img_path), x=x_left, w=disp_w, h=disp_h)
        pdf.ln(1.5)
        pdf.set_font("DejaVu", "I", 8.8)
        pdf.set_text_color(51, 65, 85)
        pdf.cell(0, 6, tr["fig_prefix"].format(idx=idx, cap=caption), align="C", new_x="LMARGIN", new_y="NEXT")
        pdf.ln(3)

    pdf.output(str(out_path))
    return out_path


def render_language_bundle(
    summary: dict[str, Any],
    lang: str,
    target_dir: Path,
    suffix_in_root: Path | None = None,
    gc_analysis: dict[str, Any] | None = None,
    profiles_summary: dict[str, Any] | None = None,
) -> int:
    tr = TEXTS[lang]
    caps = tr["captions"]
    target_dir.mkdir(parents=True, exist_ok=True)
    servers = summary.get("servers", {})
    meta = summary.get("meta", {})

    chart_entries: list[tuple[Path, str]] = []
    if servers:
        ramp_qps_img, ramp_log_img, ramp_res_img = plot_ramp(servers, meta, target_dir, tr)
        chart_entries.extend([
            (plot_cold_vs_hot(servers, target_dir, tr), caps[0]),
            (ramp_qps_img, caps[1]),
            (ramp_log_img, caps[2]),
            (ramp_res_img, caps[3]),
            (plot_transports(servers, target_dir, tr), caps[4]),
            (plot_detailed_percentiles(servers, target_dir, tr), caps[5]),
            (plot_memory_and_cpu_over_time(servers, target_dir, tr), caps[6]),
            (plot_cpu_per_core_and_split(servers, meta, target_dir, tr), caps[7]),
            (plot_memory_alloc_and_cleanup(servers, target_dir, tr), caps[8]),
        ])
    gc_img = plot_mendako_gc_diagnostics(gc_analysis, target_dir, tr)
    if gc_img is None and servers:
        gc_img = plot_mendako_dotnet_gc(servers, target_dir, tr)
    if gc_img is not None:
        chart_entries.append((gc_img, caps[9]))
    cpu_img = plot_mendako_cpu_hotspots(gc_analysis, target_dir, tr)
    if cpu_img is not None:
        chart_entries.append((cpu_img, tr["c8c_cap_cpu"]))
    cnt_img = plot_mendako_counters_timeline(gc_analysis, target_dir, tr)
    if cnt_img is not None:
        chart_entries.append((cnt_img, tr["c8c_cap_cnt"]))
    if servers:
        chart_entries.append((plot_radar_and_pareto(servers, target_dir, tr), caps[10]))
    prof_servers = (profiles_summary or {}).get("servers") or {}
    if prof_servers:
        prof_img = plot_mendako_profiles(prof_servers, target_dir, tr)
        if prof_img is not None:
            chart_entries.append((prof_img, tr["prof_cap"]))

    md_path = target_dir / f"REPORT_{lang}.md"
    pdf_path = target_dir / f"REPORT_{lang}.pdf"
    write_markdown_report(summary, md_path, tr, gc_analysis=gc_analysis, profiles_summary=profiles_summary)
    write_pdf_report(summary, chart_entries, pdf_path, tr, gc_analysis=gc_analysis, profiles_summary=profiles_summary)

    if suffix_in_root is not None:
        (suffix_in_root / f"REPORT_{lang}.md").write_text(md_path.read_text(encoding="utf-8"), encoding="utf-8")
        if pdf_path.exists():
            (suffix_in_root / f"REPORT_{lang}.pdf").write_bytes(pdf_path.read_bytes())
        if lang == "ru":
            (suffix_in_root / "REPORT.md").write_text(md_path.read_text(encoding="utf-8"), encoding="utf-8")

    return len(chart_entries)


_STD_KEYS = {
    "qps", "mean_ms", "p50_ms", "p99_ms",
    "avg_cpu_pct", "peak_rss_mb", "cache_hit_ratio_pct",
}


def _aggregate_metric_dicts(samples: list[dict[str, Any]]) -> dict[str, Any]:
    if not samples:
        return {}
    agg: dict[str, Any] = {}
    all_keys: list[str] = []
    seen_keys: set[str] = set()
    for s in samples:
        for k in s:
            if k not in seen_keys:
                seen_keys.add(k)
                all_keys.append(k)

    for k in all_keys:
        if k.endswith("_std"):
            continue
        vals = [s[k] for s in samples if k in s]
        if not vals:
            continue
        if isinstance(vals[0], (int, float)) and not isinstance(vals[0], bool):
            nums = [float(v) for v in vals]
            agg[k] = round(statistics.mean(nums), 3)
            if k in _STD_KEYS:
                agg[f"{k}_std"] = round(statistics.stdev(nums), 3) if len(nums) > 1 else 0.0
        elif isinstance(vals[0], dict):
            sub_keys: list[str] = []
            seen_sub: set[str] = set()
            for d in vals:
                if isinstance(d, dict):
                    for sk in d:
                        if sk not in seen_sub:
                            seen_sub.add(sk)
                            sub_keys.append(sk)
            sub_agg: dict[str, Any] = {}
            for sk in sub_keys:
                sub_nums = [
                    float(d[sk])
                    for d in vals
                    if isinstance(d, dict) and sk in d and isinstance(d[sk], (int, float)) and not isinstance(d[sk], bool)
                ]
                if sub_nums:
                    sub_agg[sk] = round(statistics.mean(sub_nums), 3)
            agg[k] = sub_agg
        else:
            agg[k] = vals[0]
    return agg


def _merge_pass_json_files(files: list[Path], ordered_keys: tuple[str, ...]) -> dict[str, Any] | None:
    if not files:
        return None
    parsed_files: list[tuple[int, dict[str, Any]]] = []
    for idx, fp in enumerate(sorted(files), start=1):
        try:
            data = json.loads(fp.read_text(encoding="utf-8"))
        except Exception as exc:
            print(f"[warn] failed to read {fp}: {exc}")
            continue
        p_idx = int((data.get("meta") or {}).get("pass_index") or idx)
        parsed_files.append((p_idx, data))
    if not parsed_files:
        return None
    parsed_files.sort(key=lambda item: item[0])

    merged_meta = dict(parsed_files[0][1].get("meta") or {})
    pass_hosts: list[dict[str, Any]] = []
    per_server_entries: dict[str, list[tuple[int, dict[str, Any], dict[str, Any]]]] = {}

    for p_idx, data in parsed_files:
        meta = data.get("meta") or {}
        host = meta.get("host") or {}
        pass_hosts.append({
            "pass_index": p_idx,
            "host": host,
            "server_cpus": meta.get("server_cpus") or merged_meta.get("server_cpus"),
            "load_cpus": meta.get("load_cpus") or merged_meta.get("load_cpus"),
            "timestamp_utc": meta.get("timestamp_utc") or "",
        })
        for srv_key, srv_data in (data.get("servers") or {}).items():
            if isinstance(srv_data, dict):
                per_server_entries.setdefault(srv_key, []).append((p_idx, srv_data, meta))

    if not per_server_entries:
        return None

    raw_servers: dict[str, Any] = {}
    for srv_key, entries in per_server_entries.items():
        display_name = str(entries[0][1].get("display_name") or srv_key)
        startup_vals = [float(s.get("startup_ms", 0) or 0) for _, s, _ in entries]
        idle_vals = [float(s.get("idle_rss_mb", 0) or 0) for _, s, _ in entries]

        ramp_by_target: dict[int, list[dict[str, Any]]] = {}
        for _, s, _ in entries:
            for step in s.get("ramp") or []:
                if isinstance(step, dict) and "target_rps" in step:
                    ramp_by_target.setdefault(int(step["target_rps"]), []).append(step)
        agg_ramp = []
        for target_rps in sorted(ramp_by_target):
            r_entry = _aggregate_metric_dicts(ramp_by_target[target_rps])
            r_entry["target_rps"] = target_rps
            agg_ramp.append(r_entry)

        all_protos: set[str] = set()
        for _, s, _ in entries:
            all_protos.update((s.get("transports") or {}).keys())
        agg_transports: dict[str, Any] = {}
        for proto in sorted(all_protos):
            valid = [
                s["transports"][proto]
                for _, s, _ in entries
                if isinstance((s.get("transports") or {}).get(proto), dict) and "qps" in s["transports"][proto]
            ]
            if valid:
                agg_transports[proto] = _aggregate_metric_dicts(valid)

        individual_passes: list[dict[str, Any]] = []
        for p_idx, s, p_meta in entries:
            p_list = s.get("passes") or []
            if p_list and isinstance(p_list[0], dict):
                p_item = dict(p_list[0])
            else:
                p_item = {
                    "display_name": display_name,
                    "startup_ms": s.get("startup_ms", 0.0),
                    "idle_rss_mb": s.get("idle_rss_mb", 0.0),
                    "cold": s.get("cold") or {},
                    "hot": s.get("hot") or {},
                    "transports": s.get("transports") or {},
                    "ramp": s.get("ramp") or [],
                }
            p_item["pass_index"] = p_idx
            if "host" not in p_item:
                p_item["host"] = s.get("host") or p_meta.get("host") or {}
            if "server_cpus" not in p_item:
                p_item["server_cpus"] = s.get("server_cpus") or p_meta.get("server_cpus")
            individual_passes.append(p_item)

        raw_servers[srv_key] = {
            "display_name": display_name,
            "repeats": len(entries),
            "startup_ms": round(statistics.mean(startup_vals), 2),
            "startup_ms_std": round(statistics.stdev(startup_vals), 2) if len(startup_vals) > 1 else 0.0,
            "idle_rss_mb": round(statistics.mean(idle_vals), 2),
            "idle_rss_mb_std": round(statistics.stdev(idle_vals), 2) if len(idle_vals) > 1 else 0.0,
            "cold": _aggregate_metric_dicts([s["cold"] for _, s, _ in entries if s.get("cold")]),
            "hot": _aggregate_metric_dicts([s["hot"] for _, s, _ in entries if s.get("hot")]),
            "ramp": agg_ramp,
            "transports": agg_transports,
            "passes": individual_passes,
            "host": entries[0][1].get("host") or entries[0][2].get("host") or {},
            "server_cpus": entries[0][1].get("server_cpus") or entries[0][2].get("server_cpus"),
            "load_cpus": entries[0][1].get("load_cpus") or entries[0][2].get("load_cpus"),
        }

    ordered_servers: dict[str, Any] = {}
    for k in ordered_keys:
        if k in raw_servers:
            ordered_servers[k] = raw_servers[k]
    for k, v in raw_servers.items():
        if k not in ordered_servers:
            ordered_servers[k] = v

    merged_meta["repeats"] = len(parsed_files)
    merged_meta["execution_mode"] = "parallel-per-pass"
    merged_meta["pass_hosts"] = pass_hosts
    return {"meta": merged_meta, "servers": ordered_servers}


def _merge_split_json_files(files: list[Path], ordered_keys: tuple[str, ...]) -> dict[str, Any] | None:
    if not files:
        return None
    merged_meta: dict[str, Any] = {}
    raw_servers: dict[str, Any] = {}
    for fp in sorted(files):
        try:
            data = json.loads(fp.read_text(encoding="utf-8"))
        except Exception as exc:
            print(f"[warn] failed to read {fp}: {exc}")
            continue
        if not merged_meta and isinstance(data.get("meta"), dict):
            merged_meta = dict(data["meta"])
        for k, v in (data.get("servers") or {}).items():
            if isinstance(v, dict):
                if "host" not in v and isinstance(data.get("meta", {}).get("host"), dict):
                    v["host"] = data["meta"]["host"]
                raw_servers[k] = v
    if not raw_servers:
        return None
    ordered_servers: dict[str, Any] = {}
    for k in ordered_keys:
        if k in raw_servers:
            ordered_servers[k] = raw_servers[k]
    for k, v in raw_servers.items():
        if k not in ordered_servers:
            ordered_servers[k] = v
    merged_meta["execution_mode"] = "parallel-per-server"
    return {"meta": merged_meta, "servers": ordered_servers}


def merge_split_summaries(results_dir: Path) -> None:
    """Merge per-pass or per-server JSON artifacts if unified summaries are absent."""
    summary_path = results_dir / "summary.json"
    if not summary_path.exists():
        pass_files = list((results_dir / "passes").rglob("pass_*.json")) if (results_dir / "passes").exists() else []
        pass_files += list(results_dir.glob("pass_*.json"))
        merged = _merge_pass_json_files(pass_files, _CANONICAL_SERVER_ORDER)
        if merged:
            summary_path.write_text(json.dumps(merged, indent=2), encoding="utf-8")
            print(f"Merged {len(pass_files)} per-pass summaries into {summary_path}")
        else:
            srv_files = list((results_dir / "servers").rglob("summary_*.json")) if (results_dir / "servers").exists() else []
            srv_files += list(results_dir.glob("summary_*.json"))
            merged = _merge_split_json_files(srv_files, _CANONICAL_SERVER_ORDER)
            if merged:
                summary_path.write_text(json.dumps(merged, indent=2), encoding="utf-8")
                print(f"Merged {len(merged['servers'])} per-server summaries into {summary_path}")

    profiles_path = results_dir / "profiles_summary.json"
    if not profiles_path.exists():
        prof_pass_files = (
            list((results_dir / "profile_passes").rglob("profile_pass_*.json"))
            if (results_dir / "profile_passes").exists()
            else []
        )
        prof_pass_files += list(results_dir.glob("profile_pass_*.json"))
        merged_prof = _merge_pass_json_files(prof_pass_files, _PROFILE_ORDER)
        if merged_prof:
            profiles_path.write_text(json.dumps(merged_prof, indent=2), encoding="utf-8")
            print(f"Merged {len(prof_pass_files)} per-pass profile summaries into {profiles_path}")
        else:
            prof_files = list((results_dir / "profiles").rglob("profile_*.json")) if (results_dir / "profiles").exists() else []
            prof_files += list(results_dir.glob("profile_*.json"))
            merged_prof = _merge_split_json_files(prof_files, _PROFILE_ORDER)
            if merged_prof:
                profiles_path.write_text(json.dumps(merged_prof, indent=2), encoding="utf-8")
                print(f"Merged {len(merged_prof['servers'])} per-profile summaries into {profiles_path}")


def main() -> None:
    parser = argparse.ArgumentParser(description="Generate benchmark charts and reports (RU / EN)")
    parser.add_argument("--results-dir", type=Path, default=Path("benchmarks/results"))
    parser.add_argument("--lang", choices=["ru", "en", "both"], default="both")
    args = parser.parse_args()

    results_dir = args.results_dir.resolve()
    merge_split_summaries(results_dir)
    summary_path = results_dir / "summary.json"
    summary = (
        json.loads(summary_path.read_text(encoding="utf-8"))
        if summary_path.exists()
        else {"meta": {}, "servers": {}}
    )
    profiles_path = results_dir / "profiles_summary.json"
    profiles_summary = (
        json.loads(profiles_path.read_text(encoding="utf-8"))
        if profiles_path.exists()
        else None
    )
    if not summary.get("servers") and not (profiles_summary or {}).get("servers"):
        print("No server results found in summary.json or profiles_summary.json")
        return
    if not summary.get("meta") and profiles_summary:
        summary["meta"] = profiles_summary.get("meta", {})

    gc_analysis_path = results_dir / "gc_analysis.json"
    gc_analysis = (
        json.loads(gc_analysis_path.read_text(encoding="utf-8"))
        if gc_analysis_path.exists()
        else None
    )

    setup_theme()
    langs = ["ru", "en"] if args.lang == "both" else [args.lang]
    if len(langs) == 1:
        cnt = render_language_bundle(
            summary,
            langs[0],
            results_dir,
            gc_analysis=gc_analysis,
            profiles_summary=profiles_summary,
        )
        print(f"Generated {cnt} charts + REPORT_{langs[0]}.md + REPORT_{langs[0]}.pdf in {results_dir}")
    else:
        for lg in langs:
            cnt = render_language_bundle(
                summary,
                lg,
                results_dir / lg,
                suffix_in_root=results_dir,
                gc_analysis=gc_analysis,
                profiles_summary=profiles_summary,
            )
            print(f"[{lg.upper()}] Generated {cnt} charts + REPORT_{lg}.pdf in {results_dir / lg}")


if __name__ == "__main__":
    main()
