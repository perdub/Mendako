import { useEffect, useRef } from 'react';
import * as echarts from 'echarts/core';
import { LineChart } from 'echarts/charts';
import { GridComponent, LegendComponent, TooltipComponent } from 'echarts/components';
import { CanvasRenderer } from 'echarts/renderers';
import type { EChartsCoreOption } from 'echarts/core';

echarts.use([LineChart, GridComponent, TooltipComponent, LegendComponent, CanvasRenderer]);

/** Format an ISO timestamp as HH:MM:SS or MM:SS for telemetry chart labels. */
export function formatChartTime(iso: string): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  return d.toLocaleTimeString([], { hour12: false, hour: '2-digit', minute: '2-digit', second: '2-digit' });
}

/** Format byte counters into human-readable units. */
export function formatBytesCompact(bytes: number): string {
  if (bytes < 1024) return `${bytes.toFixed(0)} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

/** Build a shared ECharts line-chart base option matching MainPage telemetry cards. */
export function buildTelemetryBaseOption(
  labels: string[],
  yAxisOverride?: Record<string, unknown>,
): EChartsCoreOption {
  return {
    animationDurationUpdate: 250,
    backgroundColor: 'transparent',
    grid: { top: 28, right: 12, bottom: 22, left: 44 },
    tooltip: {
      trigger: 'axis',
      backgroundColor: '#141414',
      borderColor: '#3c3c3c',
      textStyle: { color: '#e5e5e5', fontSize: 11 },
    },
    legend: {
      top: 0,
      right: 4,
      textStyle: { color: '#a1a1aa', fontSize: 10 },
      itemWidth: 10,
      itemHeight: 6,
    },
    xAxis: {
      type: 'category',
      boundaryGap: false,
      data: labels,
      axisLine: { lineStyle: { color: '#333' } },
      axisLabel: { color: '#a1a1aa', fontSize: 10 },
    },
    yAxis: {
      type: 'value',
      splitLine: { lineStyle: { color: '#262626' } },
      axisLabel: { color: '#a1a1aa', fontSize: 10 },
      ...yAxisOverride,
    },
  };
}

interface EChartCardProps {
  title: string;
  subtitle: string;
  option: EChartsCoreOption;
  heightClass?: string;
}

/** Responsive ECharts card component shared across Main, Tunnels, and SNI Proxy pages. */
export function EChartCard({
  title,
  subtitle,
  option,
  heightClass = 'h-40',
}: EChartCardProps) {
  const hostRef = useRef<HTMLDivElement | null>(null);
  const chartRef = useRef<echarts.ECharts | null>(null);

  useEffect(() => {
    const el = hostRef.current;
    if (!el) return;

    const instance = echarts.init(el);
    chartRef.current = instance;

    const observer = new ResizeObserver(() => {
      instance.resize();
    });
    observer.observe(el);

    return () => {
      observer.disconnect();
      instance.dispose();
      chartRef.current = null;
    };
  }, []);

  useEffect(() => {
    chartRef.current?.setOption(option, { notMerge: false, lazyUpdate: true });
  }, [option]);

  return (
    <div className="ui-card p-3.5">
      <div className="flex flex-wrap items-baseline justify-between gap-2 pb-2">
        <div className="text-xs font-medium text-white">{title}</div>
        <div className="font-mono text-[11px] text-zinc-400">{subtitle}</div>
      </div>
      <div ref={hostRef} className={`${heightClass} w-full`} />
    </div>
  );
}
