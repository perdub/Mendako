import { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Check,
  Copy,
  ExternalLink,
  Pause,
  Play,
  RefreshCw,
  RotateCcw,
  Search,
  Trash2,
  X,
} from 'lucide-react';
import { api, type IngressStatusDto } from '../api/client';

type IngressTrafficEventDto = IngressStatusDto['recentEvents'][number];
import { IpIntelDetails } from '../components/IpIntelDetails';
import {
  buildIpLookupUrl,
  extractCleanIp,
  formatEndpointDisplay,
  isPrivateOrLoopbackIp,
} from '../utils/ipLookup';

function classifyStatus(status: string): 'dropped' | 'allowed' | 'forwarded' {
  const lower = status.toLowerCase();
  if (lower.includes('drop') || lower.includes('block') || lower.includes('deny') || lower.includes('err')) {
    return 'dropped';
  }
  if (lower.includes('allow') || lower.includes('kestrel') || lower.includes('admin')) {
    return 'allowed';
  }
  return 'forwarded';
}

function statusBadgeClass(status: string): string {
  const kind = classifyStatus(status);
  if (kind === 'dropped') return 'bg-rose-500/15 text-rose-300 border-rose-500/30';
  if (kind === 'allowed') return 'bg-sky-500/15 text-sky-300 border-sky-500/30';
  return 'bg-emerald-500/15 text-emerald-300 border-emerald-500/30';
}

function matchesSearch(ev: IngressTrafficEventDto, rawQuery: string): boolean {
  const q = rawQuery.trim().toLowerCase();
  if (!q) return true;

  const clientClean = (extractCleanIp(ev.client) ?? ev.client).toLowerCase();
  const targetClean = (extractCleanIp(ev.target) ?? ev.target).toLowerCase();
  const sni = (ev.serverName ?? '').toLowerCase();
  const rule = (ev.rule ?? '').toLowerCase();

  for (const token of q.split(/\s+/)) {
    if (token.startsWith('sni:')) {
      if (!sni.includes(token.slice(4))) return false;
    } else if (token.startsWith('ip:')) {
      const needle = token.slice(3);
      if (!clientClean.includes(needle) && !targetClean.includes(needle)) return false;
    } else if (token.startsWith('rule:')) {
      if (!rule.includes(token.slice(5))) return false;
    } else {
      const hit =
        sni.includes(token) ||
        clientClean.includes(token) ||
        targetClean.includes(token) ||
        rule.includes(token) ||
        ev.protocol.toLowerCase().includes(token) ||
        ev.status.toLowerCase().includes(token);
      if (!hit) return false;
    }
  }
  return true;
}

export function SniConnectionsPage() {
  const [status, setStatus] = useState<IngressStatusDto | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [live, setLive] = useState(true);
  const [clearedAtMs, setClearedAtMs] = useState<number>(0);

  const [search, setSearch] = useState('');
  const [protoFilter, setProtoFilter] = useState<'all' | 'tls' | 'quic' | 'http' | 'ech'>('all');
  const [statusFilter, setStatusFilter] = useState<'all' | 'forwarded' | 'allowed' | 'dropped'>('all');
  const [ruleFilter, setRuleFilter] = useState('all');

  const [selectedKey, setSelectedKey] = useState<string | null>(null);
  const [copiedKey, setCopiedKey] = useState<string | null>(null);

  const fetchConnections = useCallback(async (silent = false) => {
    if (!silent) setLoading(true);
    try {
      const data = await api.getIngressStatus();
      setStatus(data);
      setError(null);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to load SNI connections.');
    } finally {
      if (!silent) setLoading(false);
    }
  }, []);

  useEffect(() => {
    void fetchConnections(false);
  }, [fetchConnections]);

  useEffect(() => {
    if (!live) return;
    const timer = window.setInterval(() => {
      void fetchConnections(true);
    }, 2000);
    return () => window.clearInterval(timer);
  }, [live, fetchConnections]);

  const allEvents = useMemo(() => {
    const raw = status?.recentEvents ?? [];
    const filteredByClear =
      clearedAtMs > 0
        ? raw.filter((ev) => Date.parse(ev.timestampUtc) > clearedAtMs)
        : raw;
    return [...filteredByClear].reverse();
  }, [status?.recentEvents, clearedAtMs]);

  const availableRules = useMemo(() => {
    const set = new Set<string>();
    for (const ev of allEvents) {
      if (ev.rule?.trim()) set.add(ev.rule.trim());
    }
    return [...set].sort((a, b) => a.localeCompare(b));
  }, [allEvents]);

  const telemetry = useMemo(() => {
    const total = allEvents.length;
    let forwarded = 0;
    let dropped = 0;
    let ech = 0;
    for (const ev of allEvents) {
      const kind = classifyStatus(ev.status);
      if (kind === 'dropped') dropped += 1;
      else if (kind === 'forwarded') forwarded += 1;
      if (ev.hasEch) ech += 1;
    }
    const pct = (n: number) => (total > 0 ? `${((n / total) * 100).toFixed(1)}%` : '0.0%');
    return {
      total,
      forwarded,
      forwardedPct: pct(forwarded),
      ech,
      echPct: pct(ech),
      dropped,
      droppedPct: pct(dropped),
    };
  }, [allEvents]);

  const filteredEvents = useMemo(() => {
    return allEvents.map((ev, idx) => ({
      ev,
      key: `${ev.timestampUtc}-${ev.client}-${ev.serverName ?? ''}-${idx}`,
    })).filter(({ ev }) => {
      if (protoFilter === 'ech' && !ev.hasEch) return false;
      if (protoFilter !== 'all' && protoFilter !== 'ech' && ev.protocol.toLowerCase() !== protoFilter) {
        return false;
      }
      if (statusFilter !== 'all' && classifyStatus(ev.status) !== statusFilter) {
        return false;
      }
      if (ruleFilter !== 'all' && ev.rule !== ruleFilter) {
        return false;
      }
      return matchesSearch(ev, search);
    });
  }, [allEvents, protoFilter, statusFilter, ruleFilter, search]);

  const selectedEntry = useMemo(() => {
    if (!selectedKey) return null;
    return filteredEvents.find((item) => item.key === selectedKey) ?? null;
  }, [filteredEvents, selectedKey]);

  const handleResetFilters = () => {
    setSearch('');
    setProtoFilter('all');
    setStatusFilter('all');
    setRuleFilter('all');
  };

  const handleCopyValue = async (key: string, value: string) => {
    try {
      await navigator.clipboard.writeText(value);
      setCopiedKey(key);
      window.setTimeout(() => {
        setCopiedKey((prev) => (prev === key ? null : prev));
      }, 1400);
    } catch {
      // Ignore clipboard failure
    }
  };

  const hasFilters = Boolean(
    search.trim() || protoFilter !== 'all' || statusFilter !== 'all' || ruleFilter !== 'all',
  );

  const selectedClientIp = selectedEntry ? extractCleanIp(selectedEntry.ev.client) : null;
  const selectedTargetIp = selectedEntry ? extractCleanIp(selectedEntry.ev.target) : null;
  const showSelectedTargetIntel = Boolean(
    selectedTargetIp && (!selectedClientIp || !isPrivateOrLoopbackIp(selectedTargetIp)),
  );

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-hidden bg-[#1e1e1e]">
      {/* Telemetry header */}
      <div className="shrink-0 border-b border-[#2b2b2b] bg-[#181818] px-4 py-3 sm:px-6">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div>
            <h2 className="text-xs font-semibold text-white">SNI Connection Telemetry</h2>
            <p className="text-[11px] text-zinc-400">
              Recent buffer: {allEvents.length.toLocaleString()} events
              {status ? ` · Total TCP: ${status.stats.totalTcpConns.toLocaleString()} · Active UDP/QUIC: ${status.stats.activeUdpSessions}` : ''}
            </p>
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <button
              type="button"
              onClick={() => setLive((v) => !v)}
              className="btn-secondary"
            >
              {live ? <Pause className="h-3 w-3" aria-hidden="true" /> : <Play className="h-3 w-3" aria-hidden="true" />}
              {live ? 'Pause Stream' : 'Resume Stream'}
            </button>
            <button
              type="button"
              onClick={() => void fetchConnections(false)}
              disabled={loading}
              className="btn-secondary"
            >
              <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} aria-hidden="true" />
              Reload
            </button>
            <button
              type="button"
              onClick={() => {
                setClearedAtMs(Date.now());
                setSelectedKey(null);
              }}
              className="btn-secondary"
            >
              <Trash2 className="h-3 w-3" aria-hidden="true" />
              Clear
            </button>
          </div>
        </div>

        <div className="mt-3 grid grid-cols-2 gap-2.5 lg:grid-cols-4">
          <div className="rounded border border-[#2b2b2b] bg-[#141414] px-3 py-2">
            <div className="text-[11px] text-zinc-400">Total Connections</div>
            <div className="mt-0.5 font-mono text-base font-semibold text-white">
              {telemetry.total.toLocaleString()}
            </div>
          </div>
          <div className="rounded border border-[#2b2b2b] bg-[#141414] px-3 py-2">
            <div className="text-[11px] text-zinc-400">Forwarded</div>
            <div className="mt-0.5 flex items-baseline gap-2 font-mono">
              <span className="text-base font-semibold text-emerald-300">
                {telemetry.forwarded.toLocaleString()}
              </span>
              <span className="text-[11px] text-zinc-500">{telemetry.forwardedPct}</span>
            </div>
          </div>
          <div className="rounded border border-[#2b2b2b] bg-[#141414] px-3 py-2">
            <div className="text-[11px] text-zinc-400">ECH / TLS 1.3</div>
            <div className="mt-0.5 flex items-baseline gap-2 font-mono">
              <span className="text-base font-semibold text-sky-300">
                {telemetry.ech.toLocaleString()}
              </span>
              <span className="text-[11px] text-zinc-500">{telemetry.echPct}</span>
            </div>
          </div>
          <div className="rounded border border-[#2b2b2b] bg-[#141414] px-3 py-2">
            <div className="text-[11px] text-zinc-400">Dropped</div>
            <div className="mt-0.5 flex items-baseline gap-2 font-mono">
              <span className="text-base font-semibold text-rose-300">
                {telemetry.dropped.toLocaleString()}
              </span>
              <span className="text-[11px] text-zinc-500">{telemetry.droppedPct}</span>
            </div>
          </div>
        </div>
      </div>

      {/* Filter bar */}
      <div className="flex shrink-0 flex-wrap items-center gap-2 border-b border-[#2b2b2b] bg-[#181818] px-4 py-2.5 sm:px-6">
        <div className="relative min-w-52 flex-1">
          <Search className="pointer-events-none absolute left-2.5 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-zinc-400" />
          <input
            type="text"
            value={search}
            onChange={(e) => setSearch(e.target.value)}
            placeholder="Filter: sni:, ip:, rule:, or text..."
            className="w-full rounded border border-[#3c3c3c] bg-[#141414] py-1.5 pl-8 pr-7 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
          />
          {search && (
            <button
              type="button"
              onClick={() => setSearch('')}
              aria-label="Clear filter"
              className="absolute right-2 top-1/2 -translate-y-1/2 text-zinc-400 hover:text-white"
            >
              <X className="h-3.5 w-3.5" />
            </button>
          )}
        </div>

        <select
          value={protoFilter}
          onChange={(e) => setProtoFilter(e.target.value as typeof protoFilter)}
          className="rounded border border-[#3c3c3c] bg-[#141414] px-2.5 py-1.5 text-xs text-zinc-200 focus:border-[var(--accent)] focus:outline-none"
        >
          <option value="all">Protocol: All</option>
          <option value="tls">Protocol: TLS</option>
          <option value="quic">Protocol: QUIC</option>
          <option value="http">Protocol: HTTP</option>
          <option value="ech">Tag: ECH</option>
        </select>

        <select
          value={statusFilter}
          onChange={(e) => setStatusFilter(e.target.value as typeof statusFilter)}
          className="rounded border border-[#3c3c3c] bg-[#141414] px-2.5 py-1.5 text-xs text-zinc-200 focus:border-[var(--accent)] focus:outline-none"
        >
          <option value="all">Status: All</option>
          <option value="forwarded">Status: Forwarded</option>
          <option value="allowed">Status: Allowed</option>
          <option value="dropped">Status: Dropped</option>
        </select>

        <select
          value={ruleFilter}
          onChange={(e) => setRuleFilter(e.target.value)}
          className="rounded border border-[#3c3c3c] bg-[#141414] px-2.5 py-1.5 text-xs text-zinc-200 focus:border-[var(--accent)] focus:outline-none"
        >
          <option value="all">Rule: All</option>
          {availableRules.map((r) => (
            <option key={r} value={r}>
              Rule: {r}
            </option>
          ))}
        </select>

        {hasFilters && (
          <button type="button" onClick={handleResetFilters} className="btn-secondary">
            <RotateCcw className="h-3 w-3" aria-hidden="true" />
            Reset
          </button>
        )}

        <span className="ml-auto text-[11px] text-zinc-500">
          {filteredEvents.length.toLocaleString()} connections shown
        </span>
      </div>

      {/* Main table + right inspector (matching Query Log layout) */}
      <div className="min-h-0 flex-1 overflow-y-auto p-4 sm:p-6">
        {error && (
          <div className="mb-4 rounded border border-red-700/60 bg-red-950/40 px-3 py-2 text-xs text-red-200">
            {error}
          </div>
        )}

        <div className="grid gap-4 lg:grid-cols-12">
          <section className="ui-card overflow-hidden lg:col-span-8">
            <div className="overflow-x-auto">
              <table className="w-full text-left font-mono text-xs">
                <thead className="border-b border-[#2b2b2b] bg-[#181818] text-[11px] text-zinc-400">
                  <tr>
                    <th className="whitespace-nowrap px-4 py-2.5 font-medium">Time</th>
                    <th className="px-4 py-2.5 font-medium">SNI Host</th>
                    <th className="px-4 py-2.5 font-medium">Status / Target</th>
                    <th className="px-4 py-2.5 font-medium">Client</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-[#252526]">
                  {loading && !status ? (
                    <tr>
                      <td colSpan={4} className="px-4 py-8 text-center text-zinc-400">
                        Loading recent SNI connections...
                      </td>
                    </tr>
                  ) : filteredEvents.length === 0 ? (
                    <tr>
                      <td colSpan={4} className="px-4 py-8 text-center text-zinc-400">
                        {allEvents.length > 0
                          ? 'No SNI connections match the current filters.'
                          : 'No SNI connection events recorded yet.'}
                      </td>
                    </tr>
                  ) : (
                    filteredEvents.map(({ ev, key }) => {
                      const isSelected = selectedKey === key;
                      const displayClient = formatEndpointDisplay(ev.client);
                      const displayTarget = formatEndpointDisplay(ev.target);
                      return (
                        <tr
                          key={key}
                          onClick={() => setSelectedKey(key)}
                          className={`cursor-pointer transition hover:bg-[#232325] ${
                            isSelected ? 'bg-[#25282c]' : ''
                          }`}
                        >
                          <td className="whitespace-nowrap px-4 py-2.5 text-[11px] text-zinc-400">
                            {new Date(ev.timestampUtc).toLocaleTimeString()}
                          </td>
                          <td className="px-4 py-2.5">
                            <div className="flex flex-wrap items-center gap-1.5">
                              <span className="rounded bg-[#262626] px-1.5 py-0.5 text-[10px] uppercase text-[var(--accent)]">
                                {ev.protocol}
                              </span>
                              {ev.hasEch && (
                                <span className="rounded border border-sky-700/60 bg-sky-950/40 px-1 py-0.5 text-[10px] text-sky-300">
                                  ECH
                                </span>
                              )}
                              <span className="font-medium text-white">
                                {ev.serverName || '<empty>'}
                              </span>
                            </div>
                          </td>
                          <td className="px-4 py-2.5">
                            <div className="flex flex-wrap items-center gap-2">
                              <span className={`rounded border px-1.5 py-0.5 text-[10px] font-medium ${statusBadgeClass(ev.status)}`}>
                                {ev.status}
                              </span>
                              <span className="text-zinc-300">{displayTarget}</span>
                            </div>
                          </td>
                          <td className="whitespace-nowrap px-4 py-2.5 text-zinc-300">
                            {displayClient}
                          </td>
                        </tr>
                      );
                    })
                  )}
                </tbody>
              </table>
            </div>
          </section>

          {/* Inspector Panel (Stitch flat divide-y layout) */}
          <aside className="self-start divide-y divide-[#262626] rounded border border-[#2b2b2b] bg-[#181818] lg:sticky lg:top-4 lg:col-span-4 lg:max-h-[calc(100vh-5rem)] lg:overflow-y-auto">
            {!selectedEntry ? (
              <div className="px-4 py-12 text-center text-xs text-zinc-400">
                Select a connection row to inspect client details, matched rule, target endpoint, and IP telemetry.
              </div>
            ) : (
              <>
                <div className="flex items-start justify-between gap-2 px-4 py-3.5">
                  <div className="min-w-0">
                    <div className="flex items-center gap-1.5">
                      <div
                        className="truncate font-mono text-xs font-semibold text-white"
                        title={selectedEntry.ev.serverName || '<empty>'}
                      >
                        {selectedEntry.ev.serverName || '<empty>'}
                      </div>
                      {selectedEntry.ev.serverName && (
                        <button
                          type="button"
                          title="Copy SNI host"
                          onClick={() => void handleCopyValue('sni', selectedEntry.ev.serverName!)}
                          className="shrink-0 rounded p-0.5 text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
                        >
                          {copiedKey === 'sni' ? (
                            <Check className="h-3 w-3 text-emerald-400" aria-hidden="true" />
                          ) : (
                            <Copy className="h-3 w-3" aria-hidden="true" />
                          )}
                        </button>
                      )}
                    </div>
                    <div className="mt-0.5 text-[11px] text-zinc-400">
                      {selectedEntry.ev.protocol.toUpperCase()}
                      {selectedEntry.ev.hasEch ? ' · ECH' : ''}
                      {' · '}
                      {new Date(selectedEntry.ev.timestampUtc).toLocaleTimeString()}
                    </div>
                  </div>
                  {selectedEntry.ev.serverName && (
                    <button
                      type="button"
                      onClick={() => setSearch(`sni:${selectedEntry.ev.serverName}`)}
                      className="shrink-0 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-0.5 text-[10px] text-zinc-300 transition hover:border-[var(--accent)] hover:text-white"
                    >
                      Filter SNI
                    </button>
                  )}
                </div>

                <div className="px-4 py-3">
                  <div className="text-[11px] text-zinc-400">Status / Rule</div>
                  <div className="mt-1 flex flex-wrap items-center gap-1.5 font-mono text-xs font-medium">
                    <span className={classifyStatus(selectedEntry.ev.status) === 'dropped' ? 'text-rose-400' : classifyStatus(selectedEntry.ev.status) === 'allowed' ? 'text-sky-400' : 'text-emerald-400'}>
                      {selectedEntry.ev.status}
                    </span>
                    {selectedEntry.ev.rule && (
                      <span className="text-zinc-300">· {selectedEntry.ev.rule}</span>
                    )}
                  </div>
                </div>

                <div className="px-4 py-3">
                  <div className="flex items-center justify-between">
                    <span className="text-[11px] text-zinc-400">Client IP</span>
                    {selectedClientIp && (
                      <button
                        type="button"
                        onClick={() => setSearch(`ip:${selectedClientIp}`)}
                        className="text-[10px] text-zinc-400 transition hover:text-[var(--accent)]"
                      >
                        Filter IP
                      </button>
                    )}
                  </div>
                  <div className="mt-1 flex items-center justify-between gap-2 font-mono text-xs">
                    <div className="flex min-w-0 items-center gap-1.5">
                      <span className="truncate text-zinc-200">{formatEndpointDisplay(selectedEntry.ev.client)}</span>
                      <button
                        type="button"
                        title="Copy client IP"
                        onClick={() => void handleCopyValue('clientIp', selectedClientIp ?? formatEndpointDisplay(selectedEntry.ev.client))}
                        className="shrink-0 rounded p-0.5 text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
                      >
                        {copiedKey === 'clientIp' ? (
                          <Check className="h-3 w-3 text-emerald-400" aria-hidden="true" />
                        ) : (
                          <Copy className="h-3 w-3" aria-hidden="true" />
                        )}
                      </button>
                    </div>
                    {selectedClientIp && (
                      <a
                        href={buildIpLookupUrl(selectedClientIp)}
                        target="_blank"
                        rel="noopener noreferrer"
                        title={`Inspect ${selectedClientIp} on Censys`}
                        className="inline-flex shrink-0 items-center gap-1 text-[11px] text-[var(--accent)] transition hover:underline"
                      >
                        Censys
                        <ExternalLink className="h-2.5 w-2.5" aria-hidden="true" />
                      </a>
                    )}
                  </div>
                  {selectedClientIp && <IpIntelDetails ip={selectedClientIp} />}
                </div>

                {showSelectedTargetIntel && selectedTargetIp && (
                  <div className="px-4 py-3">
                    <div className="text-[11px] text-zinc-400">Target Endpoint</div>
                    <div className="mt-1 flex items-center justify-between gap-2 font-mono text-xs">
                      <div className="flex min-w-0 items-center gap-1.5">
                        <span className="truncate text-zinc-200">
                          {formatEndpointDisplay(selectedEntry.ev.target)}
                        </span>
                        <button
                          type="button"
                          title="Copy target"
                          onClick={() => void handleCopyValue('target', formatEndpointDisplay(selectedEntry.ev.target))}
                          className="shrink-0 rounded p-0.5 text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
                        >
                          {copiedKey === 'target' ? (
                            <Check className="h-3 w-3 text-emerald-400" aria-hidden="true" />
                          ) : (
                            <Copy className="h-3 w-3" aria-hidden="true" />
                          )}
                        </button>
                      </div>
                      <a
                        href={buildIpLookupUrl(selectedTargetIp)}
                        target="_blank"
                        rel="noopener noreferrer"
                        title={`Inspect ${selectedTargetIp} on Censys`}
                        className="inline-flex shrink-0 items-center gap-1 text-[11px] text-[var(--accent)] transition hover:underline"
                      >
                        Censys
                        <ExternalLink className="h-2.5 w-2.5" aria-hidden="true" />
                      </a>
                    </div>
                    <IpIntelDetails ip={selectedTargetIp} />
                  </div>
                )}

                <div className="px-4 py-3">
                  <div className="text-[11px] text-zinc-400">Matched Route</div>
                  <div className="mt-1 font-mono text-xs text-zinc-200">
                    {selectedEntry.ev.rule || '—'} · {formatEndpointDisplay(selectedEntry.ev.target)}
                  </div>
                </div>

                {selectedEntry.ev.serverName && (
                  <div className="px-4 py-3">
                    <button
                      type="button"
                      onClick={() => void handleCopyValue('sni-btn', selectedEntry.ev.serverName!)}
                      className="inline-flex w-full items-center justify-center gap-1.5 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs font-medium text-zinc-200 transition hover:border-[var(--accent)] hover:text-white"
                    >
                      {copiedKey === 'sni-btn' ? (
                        <>
                          <Check className="h-3.5 w-3.5 text-emerald-400" aria-hidden="true" />
                          Copied SNI host
                        </>
                      ) : (
                        <>
                          <Copy className="h-3.5 w-3.5" aria-hidden="true" />
                          Copy SNI host
                        </>
                      )}
                    </button>
                  </div>
                )}
              </>
            )}
          </aside>
        </div>
      </div>
    </div>
  );
}
