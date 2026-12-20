import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Check,
  Copy,
  ExternalLink,
  Pause,
  Play,
  RefreshCw,
  Search,
  ShieldAlert,
  Trash2,
  X,
} from 'lucide-react';
import { api, type DnsQueryLogEntry } from '../api/client';
import { IpIntelDetails } from '../components/IpIntelDetails';
import { buildIpLookupUrl, extractCleanIp } from '../utils/ipLookup';

const MAX_DISPLAY_ENTRIES = 500;

const STATUS_FILTERS = [
  { id: 'all', label: 'All' },
  { id: 'Blocked', label: 'Blocked' },
  { id: 'Cached', label: 'Cached' },
  { id: 'Authoritative', label: 'Authoritative' },
  { id: 'SNI Proxy', label: 'SNI Proxy' },
  { id: 'Upstream', label: 'Upstream' },
  { id: 'Refused', label: 'Refused' },
  { id: 'RateLimited', label: 'Rate Limited' },
] as const;

const PROTOCOL_FILTERS = ['all', 'DoH', 'DoT', 'DoQ', 'UDP', 'TCP'] as const;

interface DnsQueryWsMessage {
  type: 'snapshot' | 'entry' | 'cleared' | string;
  capacity?: number;
  totalCount?: number;
  totalQueries?: number;
  blockedQueries?: number;
  cachedQueries?: number;
  avgElapsedMs?: number;
  entries?: DnsQueryLogEntry[];
  entry?: DnsQueryLogEntry;
}

function statusTextClass(status: string): string {
  switch (status) {
    case 'Blocked':
      return 'text-rose-400';
    case 'Refused':
    case 'RateLimited':
    case 'Error':
    case 'Dropped':
      return 'text-amber-400';
    case 'Cached':
      return 'text-emerald-400';
    case 'Authoritative':
      return 'text-violet-400';
    case 'SNI Proxy':
      return 'text-sky-400';
    case 'Upstream':
      return 'text-cyan-400';
    default:
      return 'text-zinc-300';
  }
}

function extractBackendSearchTerm(rawSearch: string): string {
  const trimmed = rawSearch.trim();
  for (const prefix of ['domain:', 'ip:', 'client:']) {
    if (trimmed.toLowerCase().startsWith(prefix)) {
      return trimmed.slice(prefix.length).trim();
    }
  }
  return trimmed;
}

export function DnsQueryLogsPage() {
  const [entries, setEntries] = useState<DnsQueryLogEntry[]>([]);
  const [totalCount, setTotalCount] = useState(0);
  const [capacity, setCapacity] = useState(32768);
  const [stats, setStats] = useState({
    totalQueries: 0,
    blockedQueries: 0,
    cachedQueries: 0,
    avgElapsedMs: 0,
  });
  const [knownClients, setKnownClients] = useState<string[]>([]);

  const [clientFilter, setClientFilter] = useState<string>('all');
  const [statusFilter, setStatusFilter] = useState<string>('all');
  const [protocolFilter, setProtocolFilter] = useState<string>('all');
  const [search, setSearch] = useState('');
  const [live, setLive] = useState(true);
  const [wsState, setWsState] = useState<'connected' | 'connecting' | 'paused'>('connecting');
  const [loading, setLoading] = useState(false);
  const [errorText, setErrorText] = useState<string | null>(null);
  const [selectedEntry, setSelectedEntry] = useState<DnsQueryLogEntry | null>(null);
  const [copiedKey, setCopiedKey] = useState<string | null>(null);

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

  const wsRef = useRef<WebSocket | null>(null);
  const backendSearch = useMemo(() => extractBackendSearchTerm(search), [search]);
  const filterRef = useRef({ statusFilter, protocolFilter, backendSearch });

  useEffect(() => {
    filterRef.current = { statusFilter, protocolFilter, backendSearch };
  }, [statusFilter, protocolFilter, backendSearch]);

  useEffect(() => {
    void api
      .getDnsClients()
      .then((list) => setKnownClients(list.map((c) => c.name)))
      .catch(() => {
        // Non-fatal if client list fails
      });
  }, []);

  const fetchQueryLogs = useCallback(async () => {
    setLoading(true);
    try {
      const data = await api.getDnsLogs({
        limit: MAX_DISPLAY_ENTRIES,
        status: statusFilter,
        protocol: protocolFilter,
        search: backendSearch || undefined,
      });
      setEntries(data.entries);
      setTotalCount(data.totalCount);
      setCapacity(data.capacity);
      setStats({
        totalQueries: data.totalQueries,
        blockedQueries: data.blockedQueries,
        cachedQueries: data.cachedQueries,
        avgElapsedMs: data.avgElapsedMs,
      });
      setErrorText(null);
    } catch (err) {
      setErrorText(err instanceof Error ? err.message : 'Failed to load DNS query logs.');
    } finally {
      setLoading(false);
    }
  }, [statusFilter, protocolFilter, backendSearch]);

  useEffect(() => {
    if (!live) {
      setWsState('paused');
      if (wsRef.current && wsRef.current.readyState <= WebSocket.OPEN) {
        wsRef.current.close();
      }
      wsRef.current = null;
      void fetchQueryLogs();
      return;
    }

    let cancelled = false;
    let reconnectTimer: number | null = null;

    const connect = () => {
      if (cancelled) return;
      setWsState('connecting');
      const f = filterRef.current;
      const qs = new URLSearchParams({
        status: f.statusFilter,
        protocol: f.protocolFilter,
        search: f.backendSearch,
        limit: String(MAX_DISPLAY_ENTRIES),
      });
      const protocol = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
      const socket = new WebSocket(`${protocol}//${window.location.host}/api/dns-logs/ws?${qs.toString()}`);
      wsRef.current = socket;

      socket.onopen = () => {
        if (!cancelled) {
          setWsState('connected');
          setErrorText(null);
        }
      };

      socket.onmessage = (event) => {
        if (cancelled) return;
        try {
          const msg = JSON.parse(String(event.data)) as DnsQueryWsMessage;
          if (msg.type === 'snapshot') {
            setEntries(msg.entries ?? []);
            setTotalCount(msg.totalCount ?? 0);
            setCapacity(msg.capacity ?? 32768);
            setStats({
              totalQueries: msg.totalQueries ?? 0,
              blockedQueries: msg.blockedQueries ?? 0,
              cachedQueries: msg.cachedQueries ?? 0,
              avgElapsedMs: msg.avgElapsedMs ?? 0,
            });
          } else if (msg.type === 'entry' && msg.entry) {
            const incoming = msg.entry;
            setTotalCount(msg.totalCount ?? 0);
            setStats((prev) => ({
              totalQueries: prev.totalQueries + 1,
              blockedQueries: prev.blockedQueries + (incoming.status === 'Blocked' ? 1 : 0),
              cachedQueries: prev.cachedQueries + (incoming.status === 'Cached' ? 1 : 0),
              avgElapsedMs: prev.avgElapsedMs,
            }));
            setEntries((prev) => [incoming, ...prev].slice(0, MAX_DISPLAY_ENTRIES));
          } else if (msg.type === 'cleared') {
            setEntries([]);
            setTotalCount(0);
            setSelectedEntry(null);
            setStats({ totalQueries: 0, blockedQueries: 0, cachedQueries: 0, avgElapsedMs: 0 });
          }
        } catch {
          // Ignore malformed frame
        }
      };

      socket.onclose = () => {
        if (cancelled) return;
        setWsState('connecting');
        reconnectTimer = window.setTimeout(connect, 1500);
      };
    };

    connect();

    return () => {
      cancelled = true;
      if (reconnectTimer !== null) window.clearTimeout(reconnectTimer);
      if (wsRef.current && wsRef.current.readyState <= WebSocket.OPEN) {
        wsRef.current.close();
      }
      wsRef.current = null;
    };
  }, [live, fetchQueryLogs]);

  useEffect(() => {
    const socket = wsRef.current;
    if (!live || !socket || socket.readyState !== WebSocket.OPEN) return;
    socket.send(
      JSON.stringify({
        type: 'filter',
        status: statusFilter,
        protocol: protocolFilter,
        search: backendSearch,
        limit: MAX_DISPLAY_ENTRIES,
      }),
    );
  }, [live, statusFilter, protocolFilter, backendSearch]);

  const clientOptions = useMemo(() => {
    const seen = new Set<string>(knownClients);
    for (const e of entries) {
      const label = e.clientName || e.clientIp;
      if (label) seen.add(label);
    }
    return Array.from(seen).sort((a, b) => a.localeCompare(b));
  }, [knownClients, entries]);

  const filteredEntries = useMemo(() => {
    const raw = search.trim().toLowerCase();
    return entries.filter((entry) => {
      const clientLabel = entry.clientName || entry.clientIp;
      if (clientFilter !== 'all' && clientLabel !== clientFilter) {
        return false;
      }
      if (!raw) return true;
      if (raw.startsWith('domain:')) {
        return entry.domain.toLowerCase().includes(raw.slice(7).trim());
      }
      if (raw.startsWith('ip:')) {
        const qIp = raw.slice(3).trim();
        return (
          entry.clientIp.toLowerCase().includes(qIp) ||
          entry.answers.some((a) => a.toLowerCase().includes(qIp))
        );
      }
      if (raw.startsWith('client:')) {
        const qCl = raw.slice(7).trim();
        return (
          (entry.clientName ?? '').toLowerCase().includes(qCl) ||
          entry.clientIp.toLowerCase().includes(qCl)
        );
      }
      return true;
    });
  }, [entries, clientFilter, search]);

  useEffect(() => {
    if (filteredEntries.length === 0) {
      setSelectedEntry(null);
      return;
    }
    setSelectedEntry((prev) =>
      prev && filteredEntries.some((e) => e.id === prev.id) ? prev : filteredEntries[0],
    );
  }, [filteredEntries]);

  const handleClear = async () => {
    try {
      await api.clearDnsLogs();
      setEntries([]);
      setTotalCount(0);
      setSelectedEntry(null);
      setStats({ totalQueries: 0, blockedQueries: 0, cachedQueries: 0, avgElapsedMs: 0 });
    } catch (err) {
      setErrorText(err instanceof Error ? err.message : 'Failed to clear DNS logs.');
    }
  };

  const handleResetFilters = () => {
    setSearch('');
    setClientFilter('all');
    setStatusFilter('all');
    setProtocolFilter('all');
  };

  const hasActiveFilters =
    Boolean(search.trim()) ||
    clientFilter !== 'all' ||
    statusFilter !== 'all' ||
    protocolFilter !== 'all';

  const blockRate = useMemo(() => {
    if (stats.totalQueries === 0) return '0.0%';
    return `${((stats.blockedQueries / stats.totalQueries) * 100).toFixed(1)}%`;
  }, [stats]);

  const cacheRate = useMemo(() => {
    if (stats.totalQueries === 0) return '0.0%';
    return `${((stats.cachedQueries / stats.totalQueries) * 100).toFixed(1)}%`;
  }, [stats]);

  const activeClientIp = selectedEntry ? extractCleanIp(selectedEntry.clientIp) : null;

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-hidden bg-[#1e1e1e]">
      <div className="flex-1 space-y-4 overflow-y-auto p-4 sm:p-6">
        {/* Telemetry Summary Strip */}
        <section className="ui-card-elevated p-4">
          <div className="flex flex-wrap items-baseline justify-between gap-2 border-b border-[#2b2b2b] pb-2.5">
            <h2 className="text-xs font-semibold text-white">DNS Query Telemetry</h2>
            <span className="font-mono text-[11px] text-zinc-400">
              Ring buffer: {totalCount.toLocaleString()} / {capacity.toLocaleString()}
            </span>
          </div>
          <div className="mt-3 grid grid-cols-2 gap-3 md:grid-cols-4">
            <div className="ui-card px-3.5 py-2.5">
              <div className="text-[11px] text-zinc-400">Logged Queries</div>
              <div className="mt-1 font-mono text-sm font-semibold text-white">
                {stats.totalQueries.toLocaleString()}
              </div>
            </div>
            <div className="ui-card px-3.5 py-2.5">
              <div className="text-[11px] text-zinc-400">Blocked</div>
              <div className="mt-1 flex items-baseline gap-2 font-mono">
                <span className="text-sm font-semibold text-rose-400">
                  {stats.blockedQueries.toLocaleString()}
                </span>
                <span className="text-[11px] text-zinc-400">{blockRate}</span>
              </div>
            </div>
            <div className="ui-card px-3.5 py-2.5">
              <div className="text-[11px] text-zinc-400">Cache Hits</div>
              <div className="mt-1 flex items-baseline gap-2 font-mono">
                <span className="text-sm font-semibold text-sky-400">
                  {stats.cachedQueries.toLocaleString()}
                </span>
                <span className="text-[11px] text-zinc-400">{cacheRate}</span>
              </div>
            </div>
            <div className="ui-card px-3.5 py-2.5">
              <div className="text-[11px] text-zinc-400">Avg Latency</div>
              <div className="mt-1 font-mono text-sm font-semibold text-white">
                {stats.avgElapsedMs.toFixed(2)} ms
              </div>
            </div>
          </div>
        </section>

        {errorText && (
          <div className="rounded border border-red-700/60 bg-red-950/40 px-3 py-2 text-xs text-red-200">
            {errorText}
          </div>
        )}

        {/* Filters & Actions Toolbar */}
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex flex-wrap items-center gap-2">
            <div className="relative w-full sm:w-72">
              <Search
                className="pointer-events-none absolute left-2.5 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-zinc-400"
                aria-hidden="true"
              />
              <input
                type="text"
                value={search}
                onChange={(e) => setSearch(e.target.value)}
                placeholder="Filter: domain:, ip:, client:, or text..."
                aria-label="Filter DNS queries"
                className="ui-input pl-8 pr-7"
              />
              {search && (
                <button
                  type="button"
                  onClick={() => setSearch('')}
                  aria-label="Clear search"
                  className="btn-icon absolute right-1 top-1/2 -translate-y-1/2 p-0.5"
                >
                  <X className="h-3 w-3" aria-hidden="true" />
                </button>
              )}
            </div>

            <select
              value={clientFilter}
              onChange={(e) => setClientFilter(e.target.value)}
              aria-label="Filter by client"
              className="ui-input w-auto"
            >
              <option value="all">Client: All</option>
              {clientOptions.map((c) => (
                <option key={c} value={c}>
                  Client: {c}
                </option>
              ))}
            </select>

            <select
              value={statusFilter}
              onChange={(e) => setStatusFilter(e.target.value)}
              aria-label="Filter by status"
              className="ui-input w-auto"
            >
              {STATUS_FILTERS.map((s) => (
                <option key={s.id} value={s.id}>
                  Status: {s.label}
                </option>
              ))}
            </select>

            <select
              value={protocolFilter}
              onChange={(e) => setProtocolFilter(e.target.value)}
              aria-label="Filter by protocol"
              className="ui-input w-auto"
            >
              {PROTOCOL_FILTERS.map((p) => (
                <option key={p} value={p}>
                  Protocol: {p === 'all' ? 'All' : p}
                </option>
              ))}
            </select>

            {hasActiveFilters && (
              <button
                type="button"
                onClick={handleResetFilters}
                className="btn-secondary"
              >
                Reset
              </button>
            )}
          </div>

          <div className="flex flex-wrap items-center gap-2">
            <span className="font-mono text-[11px] text-zinc-400">
              {filteredEntries.length} {filteredEntries.length === 1 ? 'query' : 'queries'} shown
            </span>
            <button
              type="button"
              onClick={() => setLive((v) => !v)}
              className={live ? 'btn-primary' : 'btn-secondary'}
            >
              {live ? <Pause className="h-3 w-3" aria-hidden="true" /> : <Play className="h-3 w-3" aria-hidden="true" />}
              {wsState === 'connected' ? 'Pause Stream' : wsState === 'connecting' ? 'Connecting...' : 'Resume Stream'}
            </button>
            <button
              type="button"
              onClick={() => void fetchQueryLogs()}
              disabled={loading}
              className="btn-secondary"
            >
              <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} aria-hidden="true" />
              Reload
            </button>
            <button
              type="button"
              onClick={() => void handleClear()}
              className="btn-secondary"
            >
              <Trash2 className="h-3 w-3" aria-hidden="true" />
              Clear
            </button>
          </div>
        </div>

        {/* Split Table + Inspector Panel */}
        <div className="grid grid-cols-1 gap-4 lg:grid-cols-12">
          <section className="ui-card overflow-x-auto lg:col-span-8">
            {loading && entries.length === 0 ? (
              <div className="flex h-64 items-center justify-center p-8 text-xs text-zinc-400">
                Loading DNS query log...
              </div>
            ) : filteredEntries.length === 0 ? (
              <div className="flex h-64 flex-col items-center justify-center gap-2 p-8 text-center text-xs text-zinc-400">
                <ShieldAlert className="h-6 w-6 text-zinc-400" aria-hidden="true" />
                <div>No DNS queries recorded matching the current filters.</div>
                <div className="text-[11px] text-zinc-400">
                  Ensure structured DNS Query Log is enabled under Settings / DNS logging.
                </div>
              </div>
            ) : (
              <table className="w-full min-w-[640px] text-left font-mono text-xs">
                <thead className="border-b border-[#2b2b2b] bg-[#141414] text-[11px] text-zinc-400">
                  <tr>
                    <th className="px-3 py-2.5 font-medium">Time</th>
                    <th className="px-3 py-2.5 font-medium">Request</th>
                    <th className="px-3 py-2.5 font-medium">Status / Answer</th>
                    <th className="px-3 py-2.5 font-medium">Client</th>
                    <th className="px-3 py-2.5 text-right font-medium">Latency</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-[#252526]">
                  {filteredEntries.map((entry) => {
                    const selected = selectedEntry?.id === entry.id;
                    const answerSummary =
                      entry.answers.length > 0 ? entry.answers.slice(0, 2).join(', ') : entry.responseCode;
                    return (
                      <tr
                        key={entry.id}
                        tabIndex={0}
                        aria-selected={selected}
                        onClick={() => setSelectedEntry(entry)}
                        onKeyDown={(e) => {
                          if (e.key === 'Enter' || e.key === ' ') {
                            e.preventDefault();
                            setSelectedEntry(entry);
                          }
                        }}
                        className={`cursor-pointer transition ${
                          selected ? 'bg-[#232629]' : 'hover:bg-[#1f1f1f]'
                        }`}
                      >
                        <td className="whitespace-nowrap px-3 py-2.5 text-[11px] text-zinc-400">
                          {new Date(entry.timestampUtc).toLocaleTimeString()}
                        </td>
                        <td className="max-w-xs px-3 py-2.5">
                          <div className="flex items-center gap-1.5">
                            <span className="shrink-0 rounded bg-[#2a2a2a] px-1.5 py-0.5 text-[10px] text-zinc-200">
                              {entry.queryType}
                            </span>
                            <span className="truncate text-white" title={entry.domain}>
                              {entry.domain}
                            </span>
                          </div>
                        </td>
                        <td className="max-w-xs px-3 py-2.5">
                          <div className="flex items-center gap-1.5">
                            <span className={`shrink-0 ${statusTextClass(entry.status)}`}>
                              {entry.status}
                            </span>
                            <span className="truncate text-zinc-300" title={answerSummary}>
                              {answerSummary}
                            </span>
                          </div>
                        </td>
                        <td className="whitespace-nowrap px-3 py-2.5 text-zinc-300">
                          {entry.protocol} · {entry.clientName || entry.clientIp}
                        </td>
                        <td className="whitespace-nowrap px-3 py-2.5 text-right text-zinc-400">
                          {entry.elapsedMs.toFixed(2)} ms
                        </td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            )}
          </section>

          {/* Inspector Panel (Stitch flat divide-y layout) */}
          <aside className="self-start divide-y divide-[#262626] rounded border border-[#2b2b2b] bg-[#181818] lg:sticky lg:top-4 lg:col-span-4 lg:max-h-[calc(100vh-5rem)] lg:overflow-y-auto">
            {!selectedEntry ? (
              <div className="px-4 py-12 text-center text-xs text-zinc-400">
                Select a query row to inspect client details, matched rule, answers, and IP telemetry.
              </div>
            ) : (
              <>
                <div className="flex items-start justify-between gap-2 px-4 py-3.5">
                  <div className="min-w-0">
                    <div className="flex items-center gap-1.5">
                      <div
                        className="truncate font-mono text-xs font-semibold text-white"
                        title={selectedEntry.domain}
                      >
                        {selectedEntry.domain}
                      </div>
                      <button
                        type="button"
                        title="Copy domain"
                        onClick={() => void handleCopyValue('domain', selectedEntry.domain)}
                        className="shrink-0 rounded p-0.5 text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
                      >
                        {copiedKey === 'domain' ? (
                          <Check className="h-3 w-3 text-emerald-400" aria-hidden="true" />
                        ) : (
                          <Copy className="h-3 w-3" aria-hidden="true" />
                        )}
                      </button>
                    </div>
                    <div className="mt-0.5 text-[11px] text-zinc-400">
                      {selectedEntry.queryType} · {selectedEntry.protocol} · {selectedEntry.elapsedMs.toFixed(2)} ms
                    </div>
                  </div>
                  <button
                    type="button"
                    onClick={() => setSearch(`domain:${selectedEntry.domain}`)}
                    className="shrink-0 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-0.5 text-[10px] text-zinc-300 transition hover:border-[var(--accent)] hover:text-white"
                  >
                    Filter domain
                  </button>
                </div>

                <div className="px-4 py-3">
                  <div className="text-[11px] text-zinc-400">Status / RCODE</div>
                  <div className={`mt-1 font-mono text-xs font-medium ${statusTextClass(selectedEntry.status)}`}>
                    {selectedEntry.status} · {selectedEntry.responseCode}
                  </div>
                </div>

                <div className="px-4 py-3">
                  <div className="flex items-center justify-between">
                    <span className="text-[11px] text-zinc-400">Client</span>
                    <button
                      type="button"
                      onClick={() => setClientFilter(selectedEntry.clientName || selectedEntry.clientIp)}
                      className="text-[10px] text-zinc-400 transition hover:text-[var(--accent)]"
                    >
                      Filter client
                    </button>
                  </div>
                  <div className="mt-1 flex items-center justify-between gap-2 font-mono text-xs">
                    <span className="truncate font-semibold text-white">
                      {selectedEntry.clientName || selectedEntry.clientIp}
                    </span>
                    <span className="truncate text-[11px] text-zinc-400">
                      {selectedEntry.requestHost || '—'}
                    </span>
                  </div>
                </div>

                <div className="px-4 py-3">
                  <div className="flex items-center justify-between">
                    <span className="text-[11px] text-zinc-400">Source IP</span>
                    <button
                      type="button"
                      onClick={() => setSearch(`ip:${selectedEntry.clientIp}`)}
                      className="text-[10px] text-zinc-400 transition hover:text-[var(--accent)]"
                    >
                      Filter IP
                    </button>
                  </div>
                  <div className="mt-1 flex items-center justify-between gap-2 font-mono text-xs">
                    <div className="flex min-w-0 items-center gap-1.5">
                      <span className="truncate text-zinc-200">{selectedEntry.clientIp}</span>
                      <button
                        type="button"
                        title="Copy IP"
                        onClick={() => void handleCopyValue('clientIp', selectedEntry.clientIp)}
                        className="shrink-0 rounded p-0.5 text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
                      >
                        {copiedKey === 'clientIp' ? (
                          <Check className="h-3 w-3 text-emerald-400" aria-hidden="true" />
                        ) : (
                          <Copy className="h-3 w-3" aria-hidden="true" />
                        )}
                      </button>
                    </div>
                    {activeClientIp && (
                      <a
                        href={buildIpLookupUrl(activeClientIp)}
                        target="_blank"
                        rel="noopener noreferrer"
                        title={`Inspect ${activeClientIp} on Censys`}
                        className="inline-flex shrink-0 items-center gap-1 text-[11px] text-[var(--accent)] transition hover:underline"
                      >
                        Censys
                        <ExternalLink className="h-2.5 w-2.5" aria-hidden="true" />
                      </a>
                    )}
                  </div>
                  {activeClientIp && <IpIntelDetails ip={activeClientIp} />}
                </div>

                {selectedEntry.rule && (
                  <div className="px-4 py-3">
                    <div className="text-[11px] text-zinc-400">Matched Rule</div>
                    <div className="mt-1 font-mono text-xs text-zinc-200">
                      {selectedEntry.rule}
                    </div>
                  </div>
                )}

                <div className="px-4 py-3">
                  <div className="text-[11px] text-zinc-400">
                    Answers ({selectedEntry.answers.length})
                  </div>
                  {selectedEntry.answers.length === 0 ? (
                    <div className="mt-1 text-[11px] text-zinc-500">No answer records</div>
                  ) : (
                    <div className="mt-1.5 space-y-2.5">
                      {selectedEntry.answers.map((ans, idx) => {
                        const ansIp = extractCleanIp(ans);
                        const copyId = `ans-${idx}`;
                        return (
                          <div key={`${idx}-${ans}`} className="font-mono text-xs text-zinc-200">
                            <div className="flex items-center justify-between gap-2">
                              <div className="flex min-w-0 items-center gap-1.5">
                                <span className="truncate" title={ans}>{ans}</span>
                                <button
                                  type="button"
                                  title="Copy address"
                                  onClick={() => void handleCopyValue(copyId, ansIp ?? ans)}
                                  className="shrink-0 rounded p-0.5 text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
                                >
                                  {copiedKey === copyId ? (
                                    <Check className="h-3 w-3 text-emerald-400" aria-hidden="true" />
                                  ) : (
                                    <Copy className="h-3 w-3" aria-hidden="true" />
                                  )}
                                </button>
                              </div>
                              {ansIp && (
                                <a
                                  href={buildIpLookupUrl(ansIp)}
                                  target="_blank"
                                  rel="noopener noreferrer"
                                  title={`Inspect ${ansIp} on Censys`}
                                  className="inline-flex shrink-0 items-center gap-1 text-[11px] text-[var(--accent)] transition hover:underline"
                                >
                                  Censys
                                  <ExternalLink className="h-2.5 w-2.5" aria-hidden="true" />
                                </a>
                              )}
                            </div>
                            {ansIp && <IpIntelDetails ip={ansIp} />}
                          </div>
                        );
                      })}
                    </div>
                  )}
                </div>

                <div className="px-4 py-3">
                  <button
                    type="button"
                    onClick={() => void handleCopyValue('domain-btn', selectedEntry.domain)}
                    className="inline-flex w-full items-center justify-center gap-1.5 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs font-medium text-zinc-200 transition hover:border-[var(--accent)] hover:text-white"
                  >
                    {copiedKey === 'domain-btn' ? (
                      <>
                        <Check className="h-3.5 w-3.5 text-emerald-400" aria-hidden="true" />
                        Copied domain
                      </>
                    ) : (
                      <>
                        <Copy className="h-3.5 w-3.5" aria-hidden="true" />
                        Copy domain
                      </>
                    )}
                  </button>
                </div>
              </>
            )}
          </aside>
        </div>
      </div>
    </div>
  );
}
