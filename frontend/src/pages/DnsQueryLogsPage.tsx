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

function statusBadgeStyle(status: string): string {
  switch (status) {
    case 'Blocked':
      return 'border-red-500/40 bg-red-950/50 text-red-300';
    case 'Refused':
    case 'RateLimited':
    case 'Error':
    case 'Dropped':
      return 'border-amber-500/40 bg-amber-950/50 text-amber-300';
    case 'Cached':
      return 'border-emerald-500/40 bg-emerald-950/40 text-emerald-300';
    case 'Authoritative':
      return 'border-violet-500/40 bg-violet-950/40 text-violet-300';
    case 'SNI Proxy':
      return 'border-sky-500/40 bg-sky-950/40 text-sky-300';
    case 'Upstream':
      return 'border-cyan-500/40 bg-cyan-950/40 text-cyan-300';
    default:
      return 'border-[#3a3a3a] bg-[#222222] text-zinc-300';
  }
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

  const [statusFilter, setStatusFilter] = useState<string>('all');
  const [protocolFilter, setProtocolFilter] = useState<string>('all');
  const [search, setSearch] = useState('');
  const [live, setLive] = useState(true);
  const [wsState, setWsState] = useState<'connected' | 'connecting' | 'paused'>('connecting');
  const [loading, setLoading] = useState(false);
  const [selectedEntry, setSelectedEntry] = useState<DnsQueryLogEntry | null>(null);
  const [copiedDomain, setCopiedDomain] = useState<string | null>(null);

  const wsRef = useRef<WebSocket | null>(null);
  const filterRef = useRef({ statusFilter, protocolFilter, search });

  useEffect(() => {
    filterRef.current = { statusFilter, protocolFilter, search };
  }, [statusFilter, protocolFilter, search]);

  const fetchQueryLogs = useCallback(async () => {
    setLoading(true);
    try {
      const data = await api.getDnsLogs({
        limit: MAX_DISPLAY_ENTRIES,
        status: statusFilter,
        protocol: protocolFilter,
        search: search.trim() || undefined,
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
    } catch {
      // Ignore transient network errors
    } finally {
      setLoading(false);
    }
  }, [statusFilter, protocolFilter, search]);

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
        search: f.search.trim(),
        limit: String(MAX_DISPLAY_ENTRIES),
      });
      const protocol = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
      const socket = new WebSocket(`${protocol}//${window.location.host}/api/dns-logs/ws?${qs.toString()}`);
      wsRef.current = socket;

      socket.onopen = () => {
        if (!cancelled) setWsState('connected');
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
        search: search.trim(),
        limit: MAX_DISPLAY_ENTRIES,
      }),
    );
  }, [live, statusFilter, protocolFilter, search]);

  const handleClear = async () => {
    await api.clearDnsLogs();
    setEntries([]);
    setTotalCount(0);
    setSelectedEntry(null);
    setStats({ totalQueries: 0, blockedQueries: 0, cachedQueries: 0, avgElapsedMs: 0 });
  };

  const handleCopyDomain = async (domain: string) => {
    try {
      await navigator.clipboard.writeText(domain);
      setCopiedDomain(domain);
      window.setTimeout(() => setCopiedDomain(null), 1500);
    } catch {
      // Ignore clipboard error
    }
  };

  const blockRate = useMemo(() => {
    if (stats.totalQueries === 0) return '0.0%';
    return `${((stats.blockedQueries / stats.totalQueries) * 100).toFixed(1)}%`;
  }, [stats]);

  const cacheRate = useMemo(() => {
    if (stats.totalQueries === 0) return '0.0%';
    return `${((stats.cachedQueries / stats.totalQueries) * 100).toFixed(1)}%`;
  }, [stats]);

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-hidden bg-[#1e1e1e]">
      {/* Summary KPI strip */}
      <div className="grid grid-cols-2 gap-3 border-b border-[#2b2b2b] bg-[#161616] px-4 py-3 md:grid-cols-4">
        <div className="rounded border border-[#2a2a2a] bg-[#1b1b1b] px-3 py-2">
          <div className="text-[11px] text-zinc-400">Logged Queries</div>
          <div className="mt-0.5 font-mono text-base font-semibold text-white">
            {stats.totalQueries.toLocaleString()}
          </div>
        </div>
        <div className="rounded border border-[#2a2a2a] bg-[#1b1b1b] px-3 py-2">
          <div className="text-[11px] text-zinc-400">Blocked</div>
          <div className="mt-0.5 flex items-baseline gap-2 font-mono">
            <span className="text-base font-semibold text-red-300">
              {stats.blockedQueries.toLocaleString()}
            </span>
            <span className="text-[11px] text-zinc-500">{blockRate}</span>
          </div>
        </div>
        <div className="rounded border border-[#2a2a2a] bg-[#1b1b1b] px-3 py-2">
          <div className="text-[11px] text-zinc-400">Cache Hits</div>
          <div className="mt-0.5 flex items-baseline gap-2 font-mono">
            <span className="text-base font-semibold text-emerald-300">
              {stats.cachedQueries.toLocaleString()}
            </span>
            <span className="text-[11px] text-zinc-500">{cacheRate}</span>
          </div>
        </div>
        <div className="rounded border border-[#2a2a2a] bg-[#1b1b1b] px-3 py-2">
          <div className="text-[11px] text-zinc-400">Avg Latency / Buffer</div>
          <div className="mt-0.5 flex items-baseline justify-between font-mono">
            <span className="text-base font-semibold text-white">
              {stats.avgElapsedMs.toFixed(2)} ms
            </span>
            <span className="text-[10px] text-zinc-500">
              {totalCount.toLocaleString()}/{capacity.toLocaleString()}
            </span>
          </div>
        </div>
      </div>

      {/* Filters toolbar */}
      <div className="flex flex-wrap items-center justify-between gap-3 border-b border-[#2b2b2b] bg-[#181818] px-4 py-2.5">
        <div className="flex flex-wrap items-center gap-2">
          <div className="flex items-center gap-2 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 focus-within:border-[var(--accent)]">
            <Search className="h-3.5 w-3.5 text-zinc-400" />
            <input
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Search domain, client, IP, answer..."
              className="w-60 bg-transparent text-xs text-white placeholder-zinc-500 focus:outline-none"
            />
            {search && (
              <button
                type="button"
                onClick={() => setSearch('')}
                className="text-zinc-500 hover:text-white"
              >
                <X className="h-3 w-3" />
              </button>
            )}
          </div>

          <select
            value={statusFilter}
            onChange={(e) => setStatusFilter(e.target.value)}
            className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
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
            className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
          >
            {PROTOCOL_FILTERS.map((p) => (
              <option key={p} value={p}>
                Protocol: {p === 'all' ? 'All' : p}
              </option>
            ))}
          </select>
        </div>

        <div className="flex items-center gap-2">
          <button
            type="button"
            onClick={() => setLive((v) => !v)}
            className={`inline-flex items-center gap-1.5 rounded border px-2.5 py-1.5 text-xs font-medium transition ${
              live
                ? 'border-[var(--accent)] bg-[var(--accent)] text-[var(--accent-fg)]'
                : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-300 hover:text-white'
            }`}
          >
            {live ? <Pause className="h-3 w-3" /> : <Play className="h-3 w-3" />}
            {wsState === 'connected' ? 'Live' : wsState === 'connecting' ? 'Connecting...' : 'Paused'}
          </button>

          <button
            type="button"
            onClick={() => void fetchQueryLogs()}
            disabled={loading}
            className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-zinc-200 transition hover:border-white disabled:opacity-50"
          >
            <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} />
            Reload
          </button>

          <button
            type="button"
            onClick={() => void handleClear()}
            className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-zinc-300 transition hover:border-white hover:text-white"
          >
            <Trash2 className="h-3 w-3" />
            Clear
          </button>
        </div>
      </div>

      {/* Main split: Query table + optional details drawer */}
      <div className="flex min-h-0 flex-1 overflow-hidden">
        <div className="min-w-0 flex-1 overflow-auto">
          {entries.length === 0 ? (
            <div className="flex h-full flex-col items-center justify-center gap-2 p-8 text-center text-xs text-zinc-500">
              <ShieldAlert className="h-6 w-6 text-zinc-600" />
              <div>No DNS queries recorded matching the current filters.</div>
              <div className="text-[11px] text-zinc-600">
                Make sure structured DNS Query Log is enabled under Settings / DNS logging.
              </div>
            </div>
          ) : (
            <table className="w-full border-collapse text-left text-xs">
              <thead className="sticky top-0 z-10 border-b border-[#2b2b2b] bg-[#161616] text-[11px] text-zinc-400">
                <tr>
                  <th className="px-3 py-2 font-medium">Time</th>
                  <th className="px-3 py-2 font-medium">Request</th>
                  <th className="px-3 py-2 font-medium">Response / Status</th>
                  <th className="px-3 py-2 font-medium">Client</th>
                  <th className="px-3 py-2 font-medium text-right">Time (ms)</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-[#252525]">
                {entries.map((entry) => {
                  const selected = selectedEntry?.id === entry.id;
                  const answerSummary =
                    entry.answers.length > 0 ? entry.answers.slice(0, 2).join(', ') : entry.responseCode;
                  const clientLookupIp = extractCleanIp(entry.clientIp);
                  const firstAnswerIp = entry.answers.map(extractCleanIp).find((ip): ip is string => Boolean(ip));
                  return (
                    <tr
                      key={entry.id}
                      onClick={() => setSelectedEntry((prev) => (prev?.id === entry.id ? null : entry))}
                      className={`cursor-pointer transition ${
                        selected ? 'bg-[#252b30]' : 'hover:bg-[#232323]'
                      }`}
                    >
                      <td className="whitespace-nowrap px-3 py-2 font-mono text-[11px] text-zinc-400">
                        {new Date(entry.timestampUtc).toLocaleTimeString()}
                      </td>

                      <td className="max-w-xs px-3 py-2">
                        <div className="flex items-center gap-2">
                          <span className="shrink-0 rounded bg-[#2a2a2a] px-1.5 py-0.5 font-mono text-[10px] font-medium text-zinc-200">
                            {entry.queryType}
                          </span>
                          <span className="truncate font-mono text-white" title={entry.domain}>
                            {entry.domain}
                          </span>
                        </div>
                        {entry.rule && (
                          <div className="mt-0.5 truncate text-[10px] text-zinc-500">
                            Rule: {entry.rule}
                          </div>
                        )}
                      </td>

                      <td className="max-w-sm px-3 py-2">
                        <div className="flex items-center gap-2">
                          <span
                            className={`shrink-0 rounded border px-1.5 py-0.5 text-[10px] font-medium ${statusBadgeStyle(entry.status)}`}
                          >
                            {entry.status}
                          </span>
                          <span className="truncate font-mono text-[11px] text-zinc-300" title={answerSummary}>
                            {answerSummary}
                          </span>
                          {firstAnswerIp && (
                            <a
                              href={buildIpLookupUrl(firstAnswerIp)}
                              target="_blank"
                              rel="noopener noreferrer"
                              onClick={(e) => e.stopPropagation()}
                              title={`Inspect ${firstAnswerIp} on Censys`}
                              className="inline-flex shrink-0 items-center gap-0.5 rounded border border-[#323232] bg-[#1a1a1a] px-1.5 py-0.5 text-[10px] text-zinc-400 transition hover:border-[var(--accent)] hover:text-[var(--accent)]"
                            >
                              <ExternalLink className="h-2.5 w-2.5" />
                              Censys
                            </a>
                          )}
                        </div>
                      </td>

                      <td className="px-3 py-2">
                        <div className="flex items-center gap-1.5">
                          <span className="rounded border border-[#333] bg-[#1a1a1a] px-1.5 py-0.5 font-mono text-[10px] text-zinc-300">
                            {entry.protocol}
                          </span>
                          <span className="font-medium text-zinc-200">
                            {entry.clientName || entry.clientIp}
                          </span>
                          {entry.clientName && (
                            <span className="font-mono text-[11px] text-zinc-500">
                              {entry.clientIp}
                            </span>
                          )}
                          {clientLookupIp && (
                            <a
                              href={buildIpLookupUrl(clientLookupIp)}
                              target="_blank"
                              rel="noopener noreferrer"
                              onClick={(e) => e.stopPropagation()}
                              title={`Inspect ${clientLookupIp} on Censys`}
                              className="inline-flex shrink-0 items-center gap-0.5 rounded border border-[#323232] bg-[#1a1a1a] px-1.5 py-0.5 text-[10px] text-zinc-400 transition hover:border-[var(--accent)] hover:text-[var(--accent)]"
                            >
                              <ExternalLink className="h-2.5 w-2.5" />
                              Censys
                            </a>
                          )}
                        </div>
                      </td>

                      <td className="whitespace-nowrap px-3 py-2 text-right font-mono text-[11px] text-zinc-400">
                        {entry.elapsedMs.toFixed(2)} ms
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          )}
        </div>

        {selectedEntry && (
          <aside className="hidden w-80 shrink-0 flex-col border-l border-[#2b2b2b] bg-[#181818] p-4 md:flex overflow-y-auto">
            <div className="flex items-start justify-between gap-2 border-b border-[#2b2b2b] pb-3">
              <div className="min-w-0">
                <div className="truncate font-mono text-xs font-semibold text-white">
                  {selectedEntry.domain}
                </div>
                <div className="mt-0.5 text-[11px] text-zinc-400">
                  {selectedEntry.queryType} · {selectedEntry.protocol} · {selectedEntry.elapsedMs.toFixed(2)} ms
                </div>
              </div>
              <button
                type="button"
                onClick={() => setSelectedEntry(null)}
                className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
              >
                <X className="h-3.5 w-3.5" />
              </button>
            </div>

            <div className="mt-3 space-y-3 text-xs">
              <div>
                <div className="text-[11px] text-zinc-500">Status / RCODE</div>
                <div className="mt-1 flex items-center gap-2">
                  <span className={`rounded border px-2 py-0.5 text-[11px] ${statusBadgeStyle(selectedEntry.status)}`}>
                    {selectedEntry.status}
                  </span>
                  <span className="font-mono text-zinc-300">{selectedEntry.responseCode}</span>
                </div>
              </div>

              <div>
                <div className="text-[11px] text-zinc-500">Client</div>
                <div className="mt-1 rounded border border-[#2b2b2b] bg-[#141414] px-2.5 py-2 font-mono text-[11px] text-zinc-200">
                  {selectedEntry.clientName && <div>Name: {selectedEntry.clientName}</div>}
                  <div className="flex items-center justify-between gap-2">
                    <span>IP: {selectedEntry.clientIp}</span>
                    {extractCleanIp(selectedEntry.clientIp) && (
                      <a
                        href={buildIpLookupUrl(extractCleanIp(selectedEntry.clientIp)!)}
                        target="_blank"
                        rel="noopener noreferrer"
                        title={`Inspect ${extractCleanIp(selectedEntry.clientIp)!} on Censys`}
                        className="inline-flex items-center gap-1 text-[10px] text-[var(--accent)] hover:underline"
                      >
                        Censys <ExternalLink className="h-2.5 w-2.5" />
                      </a>
                    )}
                  </div>
                  {selectedEntry.requestHost && <div>SNI / Host: {selectedEntry.requestHost}</div>}
                  {extractCleanIp(selectedEntry.clientIp) && (
                    <IpIntelDetails ip={extractCleanIp(selectedEntry.clientIp)!} />
                  )}
                </div>
              </div>

              {selectedEntry.rule && (
                <div>
                  <div className="text-[11px] text-zinc-500">Matched Rule / List</div>
                  <div className="mt-1 rounded border border-[#2b2b2b] bg-[#141414] px-2.5 py-1.5 font-mono text-[11px] text-zinc-200">
                    {selectedEntry.rule}
                  </div>
                </div>
              )}

              <div>
                <div className="text-[11px] text-zinc-500">
                  Answers ({selectedEntry.answers.length})
                </div>
                {selectedEntry.answers.length === 0 ? (
                  <div className="mt-1 text-[11px] text-zinc-500">No answer records</div>
                ) : (
                  <ul className="mt-1 space-y-1">
                    {selectedEntry.answers.map((ans, idx) => {
                      const ansIp = extractCleanIp(ans);
                      return (
                        <li
                          key={`${idx}-${ans}`}
                          className="break-all rounded border border-[#2b2b2b] bg-[#141414] px-2.5 py-1.5 font-mono text-[11px] text-zinc-200"
                        >
                          <div className="flex items-center justify-between gap-2">
                            <span>{ans}</span>
                            {ansIp && (
                              <a
                                href={buildIpLookupUrl(ansIp)}
                                target="_blank"
                                rel="noopener noreferrer"
                                title={`Inspect ${ansIp} on Censys`}
                                className="inline-flex shrink-0 items-center gap-1 text-[10px] text-[var(--accent)] hover:underline"
                              >
                                Censys <ExternalLink className="h-2.5 w-2.5" />
                              </a>
                            )}
                          </div>
                          {ansIp && <IpIntelDetails ip={ansIp} />}
                        </li>
                      );
                    })}
                  </ul>
                )}
              </div>

              <button
                type="button"
                onClick={() => void handleCopyDomain(selectedEntry.domain)}
                className="inline-flex w-full items-center justify-center gap-1.5 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-1.5 text-xs text-zinc-200 transition hover:border-[var(--accent)] hover:text-white"
              >
                {copiedDomain === selectedEntry.domain ? (
                  <>
                    <Check className="h-3.5 w-3.5 text-emerald-400" />
                    Copied domain
                  </>
                ) : (
                  <>
                    <Copy className="h-3.5 w-3.5" />
                    Copy domain
                  </>
                )}
              </button>
            </div>
          </aside>
        )}
      </div>
    </div>
  );
}
