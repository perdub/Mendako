import { useEffect, useMemo, useState } from 'react';
import type { EChartsCoreOption } from 'echarts/core';
import {
  api,
  type DesktopStatusDto,
  type MetricsOverviewDto,
  type ServiceStatus,
  type StatusAddress,
  type StatusInterface,
} from '../api/client';
import {
  buildTelemetryBaseOption,
  EChartCard,
  formatBytesCompact,
  formatChartTime,
} from '../components/EChartCard';

interface MainPageProps {
  status: ServiceStatus | null;
  clockOffsetMs: number;
  desktopStatus?: DesktopStatusDto | null;
  onRefreshDesktop?: () => Promise<DesktopStatusDto | null>;
}

function formatUptime(totalSeconds: number): string {
  const safe = Math.max(0, Math.floor(totalSeconds));
  const days = Math.floor(safe / 86400);
  const hours = Math.floor((safe % 86400) / 3600);
  const minutes = Math.floor((safe % 3600) / 60);
  const seconds = safe % 60;
  const pad = (value: number) => String(value).padStart(2, '0');
  if (days > 0) {
    return `${days}d ${pad(hours)}h ${pad(minutes)}m ${pad(seconds)}s`;
  }
  return `${pad(hours)}h ${pad(minutes)}m ${pad(seconds)}s`;
}

function formatTimestamp(iso: string): string {
  const parsed = Date.parse(iso);
  if (Number.isNaN(parsed)) {
    return iso;
  }
  return new Date(parsed).toLocaleString();
}

function formatScopeLabel(scope: StatusAddress['scope']): string {
  switch (scope) {
    case 'public':
      return 'public';
    case 'private':
      return 'private';
    case 'link-local':
      return 'link-local';
    default:
      return scope;
  }
}

function scopeTextClass(scope: StatusAddress['scope']): string {
  switch (scope) {
    case 'public':
      return 'text-emerald-400';
    case 'private':
      return 'text-sky-400';
    case 'link-local':
      return 'text-amber-400';
    default:
      return 'text-neutral-400';
  }
}

function PrimaryInterfaceRow({ iface }: { iface: StatusInterface }) {
  const routableAddresses = iface.addresses.filter((addr) => addr.scope !== 'link-local');
  const visibleAddresses = routableAddresses.length > 0 ? routableAddresses : iface.addresses;
  const showDesc = Boolean(iface.description && iface.description !== iface.name);

  return (
    <div className="ui-card px-4 py-3.5">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <div className="flex flex-wrap items-baseline gap-2.5">
          <span className="font-mono text-sm font-medium text-white">{iface.name}</span>
          <span className="text-xs text-zinc-400">{iface.type}</span>
          {showDesc && <span className="text-xs text-zinc-400">{iface.description}</span>}
        </div>
        <span className="text-xs text-zinc-400">
          {iface.status.toLowerCase() === 'up' ? 'Online' : iface.status}
        </span>
      </div>

      {visibleAddresses.length === 0 ? (
        <div className="mt-2.5 text-xs text-zinc-400">No assigned IP addresses</div>
      ) : (
        <div className="mt-3 divide-y divide-[#2b2b2b] border-t border-[#2b2b2b]">
          {visibleAddresses.map((addr) => (
            <div
              key={`${iface.name}-${addr.address}-${addr.prefixLength}`}
              className="flex flex-wrap items-center justify-between gap-3 py-1.5 text-xs"
            >
              <span className="font-mono text-zinc-200">
                {addr.address}/{addr.prefixLength}
              </span>
              <div className="flex items-center gap-3">
                <span className="text-zinc-400">{addr.family}</span>
                <span className={`w-16 text-right font-mono ${scopeTextClass(addr.scope)}`}>
                  {formatScopeLabel(addr.scope)}
                </span>
              </div>
            </div>
          ))}
        </div>
      )}
    </div>
  );
}

export function MainPage({
  status,
  clockOffsetMs,
  desktopStatus = null,
  onRefreshDesktop,
}: MainPageProps) {
  const [desktopBusy, setDesktopBusy] = useState(false);
  const [desktopMessage, setDesktopMessage] = useState<string | null>(null);
  const [nowMs, setNowMs] = useState(() => Date.now());
  const [metrics, setMetrics] = useState<MetricsOverviewDto | null>(null);

  useEffect(() => {
    const timer = window.setInterval(() => {
      setNowMs(Date.now());
    }, 1000);
    return () => window.clearInterval(timer);
  }, []);

  useEffect(() => {
    let cancelled = false;
    const poll = async () => {
      try {
        const data = await api.getMetrics();
        if (!cancelled) {
          setMetrics(data);
        }
      } catch {
        // Ignore transient poll failure
      }
    };

    void poll();
    const timer = window.setInterval(() => void poll(), 2000);
    return () => {
      cancelled = true;
      window.clearInterval(timer);
    };
  }, []);

  const liveUptimeSeconds = useMemo(() => {
    if (!status) {
      return 0;
    }
    const startedMs = Date.parse(status.startedAtUtc);
    if (!Number.isNaN(startedMs)) {
      return Math.max(0, Math.floor((nowMs + clockOffsetMs - startedMs) / 1000));
    }
    return status.uptimeSeconds;
  }, [status, nowMs, clockOffsetMs]);

  const primaryInterfaces = useMemo(() => {
    const list = status?.interfaces ?? [];
    return list.filter((item) => item.category === 'primary');
  }, [status]);

  const shortCommit = status?.commit ? status.commit.slice(0, 7) : 'local';

  const chartOptions = useMemo(() => {
    const history = metrics?.history ?? [];
    const labels = history.map((p) => formatChartTime(p.timestampUtc));

    const dnsOption: EChartsCoreOption = {
      ...buildTelemetryBaseOption(labels),
      series: [
        {
          name: 'Total req/s',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => p.dnsQps),
          lineStyle: { width: 2, color: '#38bdf8' },
          areaStyle: { color: 'rgba(56, 189, 248, 0.14)' },
        },
        {
          name: 'Blocked req/s',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => p.dnsBlockedQps),
          lineStyle: { width: 2, color: '#f43f5e' },
          areaStyle: { color: 'rgba(244, 63, 94, 0.12)' },
        },
      ],
    };

    const trafficOption: EChartsCoreOption = {
      ...buildTelemetryBaseOption(labels),
      series: [
        {
          name: 'RX KB/s',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => Number((p.ingressRxBytesPerSec / 1024).toFixed(2))),
          lineStyle: { width: 2, color: '#34d399' },
          areaStyle: { color: 'rgba(52, 211, 153, 0.15)' },
        },
        {
          name: 'TX KB/s',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => Number((p.ingressTxBytesPerSec / 1024).toFixed(2))),
          lineStyle: { width: 2, color: '#60a5fa' },
          areaStyle: { color: 'rgba(96, 165, 250, 0.12)' },
        },
      ],
    };

    const cpuOption: EChartsCoreOption = {
      ...buildTelemetryBaseOption(labels, { min: 0, max: 100 }),
      series: [
        {
          name: 'CPU %',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => p.cpuPercent),
          lineStyle: { width: 2, color: '#fbbf24' },
          areaStyle: { color: 'rgba(251, 191, 36, 0.14)' },
        },
      ],
    };

    const memoryOption: EChartsCoreOption = {
      ...buildTelemetryBaseOption(labels),
      series: [
        {
          name: 'Working Set MB',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => p.memoryWorkingSetMb),
          lineStyle: { width: 2, color: '#a78bfa' },
          areaStyle: { color: 'rgba(167, 139, 250, 0.15)' },
        },
        {
          name: 'Managed Heap MB',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => p.memoryManagedMb),
          lineStyle: { width: 2, color: '#a1a1aa' },
        },
      ],
    };

    return { dnsOption, trafficOption, cpuOption, memoryOption };
  }, [metrics]);

  const current = metrics?.current;

  return (
    <main className="min-h-0 flex-1 overflow-y-auto bg-[#1e1e1e]">
      <div className="mx-auto max-w-5xl space-y-6 px-4 py-6 sm:px-6">
        <div className="border-b border-[#2b2b2b] pb-4">
          <h1 className="text-lg font-semibold text-white">Overview</h1>
          <p className="mt-1 text-xs text-zinc-400">
            Live telemetry, service uptime, build version, and primary network interfaces.
          </p>
        </div>

        {desktopStatus?.hostMode === 'desktop' && (
          <section className="ui-card-elevated p-5">
            <div className="flex flex-wrap items-center justify-between gap-3 border-b border-[#2b2b2b] pb-3">
              <div>
                <h2 className="text-sm font-semibold text-white">Windows DNS Adapter Control</h2>
                <p className="mt-0.5 text-xs text-zinc-400">
                  Plain DNS ({desktopStatus.listenAddress}:{desktopStatus.plainPort}) •{' '}
                  {desktopStatus.binding.active
                    ? `Active on ${desktopStatus.binding.boundAdapters.join(', ')}`
                    : 'Not bound to system adapters (original DNS untouched)'}
                </p>
              </div>
              <div className="flex flex-wrap items-center gap-2">
                {desktopStatus.binding.active ? (
                  <button
                    type="button"
                    disabled={desktopBusy}
                    onClick={async () => {
                      setDesktopBusy(true);
                      setDesktopMessage(null);
                      try {
                        const res = await api.restoreDesktopDns();
                        await onRefreshDesktop?.();
                        setDesktopMessage(res.lastError || 'Restored original Windows adapter DNS settings.');
                      } finally {
                        setDesktopBusy(false);
                      }
                    }}
                    className="btn-secondary"
                  >
                    Restore Original DNS
                  </button>
                ) : (
                  <button
                    type="button"
                    disabled={desktopBusy || desktopStatus.adapters.length === 0}
                    onClick={async () => {
                      setDesktopBusy(true);
                      setDesktopMessage(null);
                      try {
                        const names = desktopStatus.adapters.map((a) => a.name);
                        const res = await api.applyDesktopDns(names);
                        await onRefreshDesktop?.();
                        setDesktopMessage(
                          res.lastError || `Bound Windows DNS to 127.0.0.1 on ${res.boundAdapters.join(', ')}.`,
                        );
                      } finally {
                        setDesktopBusy(false);
                      }
                    }}
                    className="btn-primary"
                  >
                    Bind All Active Adapters
                  </button>
                )}
              </div>
            </div>
            {(desktopMessage || desktopStatus.binding.lastError) && (
              <p className="mt-3 text-xs text-zinc-300">
                {desktopMessage ?? desktopStatus.binding.lastError}
              </p>
            )}
          </section>
        )}

        {!status ? (
          <div className="ui-card px-4 py-6 text-sm text-zinc-400">
            Loading service status...
          </div>
        ) : (
          <>
            <section className="ui-card-elevated p-5">
              <div className="border-b border-[#2b2b2b] pb-3">
                <h2 className="text-sm font-medium text-white">Runtime</h2>
                <p className="mt-0.5 text-xs text-zinc-400">
                  Started at {formatTimestamp(status.startedAtUtc)}
                </p>
              </div>

              <div className="mt-4 grid grid-cols-1 gap-3 sm:grid-cols-4">
                <div className="ui-card px-4 py-3">
                  <div className="text-[11px] text-zinc-400">Uptime</div>
                  <div className="mt-1 font-mono text-base font-medium text-white">
                    {formatUptime(liveUptimeSeconds)}
                  </div>
                </div>

                <div className="ui-card px-4 py-3">
                  <div className="text-[11px] text-zinc-400">Version</div>
                  <div className="mt-1 flex items-baseline gap-2">
                    <span className="font-mono text-base font-medium text-white">
                      {status.version}
                    </span>
                    <span
                      className="font-mono text-xs text-zinc-400"
                      title={status.commit ?? 'No commit metadata'}
                    >
                      {shortCommit}
                    </span>
                  </div>
                </div>

                <div className="ui-card px-4 py-3">
                  <div className="text-[11px] text-zinc-400">DNS Queries (Total / Blocked)</div>
                  <div className="mt-1 font-mono text-base font-medium text-white">
                    {(current?.dnsTotalQueries ?? 0).toLocaleString()} /{' '}
                    <span className="text-rose-400">
                      {(current?.dnsBlockedQueries ?? 0).toLocaleString()}
                    </span>
                  </div>
                </div>

                <div className="ui-card px-4 py-3">
                  <div className="text-[11px] text-zinc-400">Ingress Traffic (RX / TX)</div>
                  <div className="mt-1 font-mono text-base font-medium text-white">
                    {formatBytesCompact(current?.ingressTotalBytesRx ?? 0)} /{' '}
                    {formatBytesCompact(current?.ingressTotalBytesTx ?? 0)}
                  </div>
                </div>
              </div>
            </section>

            <section className="ui-card-elevated p-5">
              <div className="flex flex-wrap items-baseline justify-between gap-2 border-b border-[#2b2b2b] pb-3">
                <div>
                  <h2 className="text-sm font-medium text-white">Live Telemetry</h2>
                  <p className="mt-0.5 text-xs text-zinc-400">
                    Last 3 minutes sampled every 2 seconds ({metrics?.processorCount ?? 1} CPU core(s)).
                  </p>
                </div>
                {current && (
                  <div className="font-mono text-[11px] text-zinc-400">
                    Active TCP: {current.ingressActiveTcp} · QUIC/UDP: {current.ingressActiveUdp} · Drops:{' '}
                    {current.ingressDrops}
                  </div>
                )}
              </div>

              <div className="mt-4 grid grid-cols-1 gap-4 lg:grid-cols-2">
                <EChartCard
                  title="DNS Requests"
                  subtitle={`${current?.dnsQps ?? 0} req/s (${current?.dnsBlockedQps ?? 0} blocked/s)`}
                  option={chartOptions.dnsOption}
                  heightClass="h-44"
                />
                <EChartCard
                  title="Ingress Traffic (RX / TX)"
                  subtitle={`RX ${((current?.ingressRxBytesPerSec ?? 0) / 1024).toFixed(1)} KB/s · TX ${((current?.ingressTxBytesPerSec ?? 0) / 1024).toFixed(1)} KB/s`}
                  option={chartOptions.trafficOption}
                  heightClass="h-44"
                />
                <EChartCard
                  title="Process CPU Usage"
                  subtitle={`${current?.cpuPercent ?? 0}%`}
                  option={chartOptions.cpuOption}
                  heightClass="h-44"
                />
                <EChartCard
                  title="Process Memory Usage"
                  subtitle={`${current?.memoryWorkingSetMb ?? 0} MB RSS · ${current?.memoryManagedMb ?? 0} MB GC`}
                  option={chartOptions.memoryOption}
                  heightClass="h-44"
                />
              </div>
            </section>

            <section className="ui-card-elevated p-5">
              <div className="border-b border-[#2b2b2b] pb-3">
                <h2 className="text-sm font-medium text-white">Network Interfaces</h2>
                <p className="mt-0.5 text-xs text-zinc-400">
                  Primary host interfaces used for external and LAN traffic.
                </p>
              </div>

              <div className="mt-4 space-y-2.5">
                {primaryInterfaces.length === 0 ? (
                  <div className="ui-card px-4 py-3 text-xs text-zinc-400">
                    No primary interfaces detected.
                  </div>
                ) : (
                  primaryInterfaces.map((iface) => (
                    <PrimaryInterfaceRow key={iface.name} iface={iface} />
                  ))
                )}
              </div>
            </section>
          </>
        )}
      </div>
    </main>
  );
}
