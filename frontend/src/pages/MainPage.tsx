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
    <div className="border border-neutral-800 bg-[#181818] px-4 py-3.5">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <div className="flex flex-wrap items-baseline gap-2.5">
          <span className="font-mono text-sm font-medium text-neutral-100">{iface.name}</span>
          <span className="text-xs text-neutral-500">{iface.type}</span>
          {showDesc && <span className="text-xs text-neutral-500">{iface.description}</span>}
        </div>
        <span className="text-xs text-neutral-500">
          {iface.status.toLowerCase() === 'up' ? 'Online' : iface.status}
        </span>
      </div>

      {visibleAddresses.length === 0 ? (
        <div className="mt-2.5 text-xs text-neutral-500">No assigned IP addresses</div>
      ) : (
        <div className="mt-3 divide-y divide-neutral-800/80 border-t border-neutral-800/80">
          {visibleAddresses.map((addr) => (
            <div
              key={`${iface.name}-${addr.address}-${addr.prefixLength}`}
              className="flex flex-wrap items-center justify-between gap-3 py-1.5 text-xs"
            >
              <span className="font-mono text-neutral-200">
                {addr.address}/{addr.prefixLength}
              </span>
              <div className="flex items-center gap-3">
                <span className="text-neutral-500">{addr.family}</span>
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

  const primaryInterfaces = useMemo(() => {
    const list = status?.interfaces ?? [];
    return list.filter((item) => item.category === 'primary');
  }, [status]);

  const shortCommit = status?.commit ? status.commit.slice(0, 7) : 'local';

  return (
    <main className="min-h-0 flex-1 overflow-y-auto bg-[#1e1e1e]">
      <div className="mx-auto max-w-5xl space-y-6 px-6 py-6">
        <div className="border-b border-neutral-800 pb-4">
          <h1 className="text-lg font-semibold text-neutral-100">Overview</h1>
          <p className="mt-1 text-xs text-neutral-400">
            Service uptime, build version, and primary network interfaces.
          </p>
        </div>

        {!status ? (
          <div className="border border-neutral-800 bg-[#181818] px-4 py-6 text-sm text-neutral-400">
            Loading service status...
          </div>
        ) : (
          <>
            <section className="border border-neutral-800 bg-[#1b1b1b] p-5">
              <div className="border-b border-neutral-800 pb-3">
                <h2 className="text-sm font-medium text-neutral-100">Runtime</h2>
                <p className="mt-0.5 text-xs text-neutral-400">
                  Started at {formatTimestamp(status.startedAtUtc)}
                </p>
              </div>

              <div className="mt-4 grid grid-cols-1 gap-3 sm:grid-cols-3">
                <div className="border border-neutral-800 bg-[#181818] px-4 py-3">
                  <div className="text-[11px] text-neutral-500">Uptime</div>
                  <div className="mt-1 font-mono text-base font-medium text-neutral-100">
                    {formatUptime(liveUptimeSeconds)}
                  </div>
                </div>

                <div className="border border-neutral-800 bg-[#181818] px-4 py-3">
                  <div className="text-[11px] text-neutral-500">Version</div>
                  <div className="mt-1 flex items-baseline gap-2">
                    <span className="font-mono text-base font-medium text-neutral-100">
                      {status.version}
                    </span>
                    <span
                      className="font-mono text-xs text-neutral-400"
                      title={status.commit ?? 'No commit metadata'}
                    >
                      {shortCommit}
                    </span>
                  </div>
                </div>

                <div className="border border-neutral-800 bg-[#181818] px-4 py-3">
                  <div className="text-[11px] text-neutral-500">Listeners</div>
                  <div className="mt-1.5 font-mono text-xs text-neutral-200">
                    {status.transports.join(' · ')}
                  </div>
                </div>
              </div>
            </section>

            <section className="border border-neutral-800 bg-[#1b1b1b] p-5">
              <div className="border-b border-neutral-800 pb-3">
                <h2 className="text-sm font-medium text-neutral-100">Network Interfaces</h2>
                <p className="mt-0.5 text-xs text-neutral-400">
                  Primary host interfaces used for external and LAN traffic.
                </p>
              </div>

              <div className="mt-4 space-y-2.5">
                {primaryInterfaces.length === 0 ? (
                  <div className="border border-neutral-800 bg-[#181818] px-4 py-3 text-xs text-neutral-500">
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
