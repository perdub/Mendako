import { useEffect, useMemo, useState } from 'react';
import type { ServiceStatus, StatusAddress, StatusInterface } from '../api/client';

interface MainPageProps {
  status: ServiceStatus | null;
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

function scopeBadgeClass(scope: StatusAddress['scope']): string {
  switch (scope) {
    case 'public':
      return 'border-emerald-700/60 bg-emerald-950/50 text-emerald-300';
    case 'private':
      return 'border-sky-700/60 bg-sky-950/50 text-sky-300';
    case 'link-local':
      return 'border-amber-700/60 bg-amber-950/40 text-amber-300';
    case 'loopback':
      return 'border-neutral-700 bg-neutral-900 text-neutral-400';
    default:
      return 'border-neutral-700 bg-neutral-900 text-neutral-300';
  }
}

function InterfaceCard({ iface }: { iface: StatusInterface }) {
  const isUp = iface.status.toLowerCase() === 'up';
  return (
    <div className="border border-neutral-800 bg-[#181818] px-4 py-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <span className="font-mono text-sm font-medium text-neutral-100">{iface.name}</span>
          <span className="border border-neutral-800 bg-[#1e1e1e] px-1.5 py-0.5 text-[11px] text-neutral-400">
            {iface.type}
          </span>
          <span
            className={`border px-1.5 py-0.5 text-[11px] ${
              iface.category === 'primary'
                ? 'border-[var(--accent)]/50 bg-[var(--accent)]/10 text-[var(--accent)]'
                : 'border-neutral-700 bg-neutral-900 text-neutral-400'
            }`}
          >
            {iface.category}
          </span>
        </div>
        <span
          className={`border px-1.5 py-0.5 text-[11px] ${
            isUp
              ? 'border-emerald-700/60 bg-emerald-950/50 text-emerald-300'
              : 'border-neutral-700 bg-neutral-900 text-neutral-500'
          }`}
        >
          {iface.status}
        </span>
      </div>

      {iface.description && iface.description !== iface.name && (
        <div className="mt-1 text-xs text-neutral-500">{iface.description}</div>
      )}

      {iface.addresses.length === 0 ? (
        <div className="mt-2 text-xs text-neutral-500">No assigned IP addresses</div>
      ) : (
        <div className="mt-2.5 flex flex-wrap gap-1.5">
          {iface.addresses.map((addr) => (
            <div
              key={`${iface.name}-${addr.address}-${addr.prefixLength}`}
              className="flex items-center gap-1.5 border border-neutral-800 bg-[#141414] px-2 py-1"
            >
              <span className="font-mono text-xs text-neutral-200">
                {addr.address}/{addr.prefixLength}
              </span>
              <span className={`border px-1 py-0.2 text-[10px] ${scopeBadgeClass(addr.scope)}`}>
                {addr.scope}
              </span>
            </div>
          ))}
        </div>
      )}
    </div>
  );
}

export function MainPage({ status }: MainPageProps) {
  const [nowMs, setNowMs] = useState(() => Date.now());

  useEffect(() => {
    const timer = window.setInterval(() => {
      setNowMs(Date.now());
    }, 1000);
    return () => window.clearInterval(timer);
  }, []);

  const liveUptimeSeconds = useMemo(() => {
    if (!status) {
      return 0;
    }
    const startedMs = Date.parse(status.startedAtUtc);
    if (!Number.isNaN(startedMs)) {
      return Math.max(status.uptimeSeconds, Math.floor((nowMs - startedMs) / 1000));
    }
    return status.uptimeSeconds;
  }, [status, nowMs]);

  const { primaryInterfaces, secondaryInterfaces } = useMemo(() => {
    const list = status?.interfaces ?? [];
    return {
      primaryInterfaces: list.filter((item) => item.category === 'primary'),
      secondaryInterfaces: list.filter((item) => item.category !== 'primary'),
    };
  }, [status]);

  const shortCommit = status?.commit ? status.commit.slice(0, 7) : 'local';

  return (
    <main className="min-h-0 flex-1 overflow-y-auto bg-[#1e1e1e]">
      <div className="mx-auto max-w-5xl space-y-6 px-6 py-6">
        <div className="border-b border-neutral-800 pb-4">
          <h1 className="text-lg font-semibold text-neutral-100">Overview</h1>
          <p className="mt-1 text-xs text-neutral-400">
            Runtime uptime, build metadata, and listening network interfaces.
          </p>
        </div>

        {!status ? (
          <div className="border border-neutral-800 bg-[#181818] px-4 py-6 text-sm text-neutral-400">
            Loading service status...
          </div>
        ) : (
          <>
            <section className="border border-neutral-800 bg-[#1b1b1b] p-5">
              <div className="flex flex-wrap items-center justify-between gap-3 border-b border-neutral-800 pb-3">
                <div>
                  <h2 className="text-sm font-medium text-neutral-100">Service &amp; Runtime</h2>
                  <p className="mt-0.5 text-xs text-neutral-400">
                    Started at {formatTimestamp(status.startedAtUtc)}
                  </p>
                </div>
                <span className="border border-[var(--accent)]/60 bg-[var(--accent)]/15 px-2.5 py-1 text-xs font-medium text-[var(--accent)]">
                  {status.status}
                </span>
              </div>

              <div className="mt-4 grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4">
                <div className="border border-neutral-800 bg-[#181818] px-3.5 py-3">
                  <div className="text-[11px] text-neutral-500">Uptime</div>
                  <div className="mt-1 font-mono text-base font-medium text-neutral-100">
                    {formatUptime(liveUptimeSeconds)}
                  </div>
                </div>

                <div className="border border-neutral-800 bg-[#181818] px-3.5 py-3">
                  <div className="text-[11px] text-neutral-500">Version &amp; Commit</div>
                  <div className="mt-1 flex items-baseline gap-2">
                    <span className="font-mono text-base font-medium text-neutral-100">
                      {status.version}
                    </span>
                    <span
                      className="font-mono text-xs text-neutral-400"
                      title={status.commit ?? 'No commit metadata'}
                    >
                      ({shortCommit})
                    </span>
                  </div>
                </div>

                <div className="border border-neutral-800 bg-[#181818] px-3.5 py-3">
                  <div className="text-[11px] text-neutral-500">Pipeline &amp; Scripts</div>
                  <div className="mt-1 font-mono text-base font-medium text-neutral-100">
                    {status.pipelineNodeCount} nodes / {status.discoveredScriptCount} scripts
                  </div>
                </div>

                <div className="border border-neutral-800 bg-[#181818] px-3.5 py-3">
                  <div className="text-[11px] text-neutral-500">Active Transports</div>
                  <div className="mt-1.5 flex flex-wrap gap-1.5">
                    {status.transports.map((transport) => (
                      <span
                        key={transport}
                        className="border border-neutral-700 bg-[#141414] px-2 py-0.5 font-mono text-xs text-neutral-200"
                      >
                        {transport}
                      </span>
                    ))}
                  </div>
                </div>
              </div>
            </section>

            <section className="border border-neutral-800 bg-[#1b1b1b] p-5">
              <div className="border-b border-neutral-800 pb-3">
                <h2 className="text-sm font-medium text-neutral-100">Network Interfaces</h2>
                <p className="mt-0.5 text-xs text-neutral-400">
                  DNS &amp; web services bind wildcard listeners across host interfaces; primary
                  physical/routable interfaces are separated from virtual and loopback interfaces.
                </p>
              </div>

              <div className="mt-4 space-y-5">
                <div>
                  <div className="mb-2 flex items-center justify-between">
                    <h3 className="text-xs font-medium uppercase tracking-wider text-neutral-300">
                      Primary Interfaces ({primaryInterfaces.length})
                    </h3>
                  </div>
                  {primaryInterfaces.length === 0 ? (
                    <div className="border border-neutral-800 bg-[#181818] px-4 py-3 text-xs text-neutral-500">
                      No primary interfaces detected.
                    </div>
                  ) : (
                    <div className="space-y-2">
                      {primaryInterfaces.map((iface) => (
                        <InterfaceCard key={iface.name} iface={iface} />
                      ))}
                    </div>
                  )}
                </div>

                <div>
                  <div className="mb-2 flex items-center justify-between">
                    <h3 className="text-xs font-medium uppercase tracking-wider text-neutral-400">
                      Virtual / Internal &amp; Loopback ({secondaryInterfaces.length})
                    </h3>
                  </div>
                  {secondaryInterfaces.length === 0 ? (
                    <div className="border border-neutral-800 bg-[#181818] px-4 py-3 text-xs text-neutral-500">
                      No virtual or loopback interfaces detected.
                    </div>
                  ) : (
                    <div className="space-y-2">
                      {secondaryInterfaces.map((iface) => (
                        <InterfaceCard key={iface.name} iface={iface} />
                      ))}
                    </div>
                  )}
                </div>
              </div>
            </section>
          </>
        )}
      </div>
    </main>
  );
}
