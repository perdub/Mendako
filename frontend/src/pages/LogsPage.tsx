import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { ExternalLink, RefreshCw, Search, Trash2, X } from 'lucide-react';
import { api, type IngressStatusDto, type LogEntry } from '../api/client';
import { IpIntelDetails } from '../components/IpIntelDetails';
import { loadLogsPreferences, saveLogsPreferences } from '../settings/storage';
import { buildIpLookupUrl, extractCleanIp, splitTextWithIps } from '../utils/ipLookup';

const LOG_LEVELS = ['Trace', 'Debug', 'Information', 'Warning', 'Error', 'Critical'] as const;
const MAX_DISPLAY_ENTRIES = 1000;

type LogsTab = 'sni' | 'system';

interface LogWsMessage {
  type: 'snapshot' | 'entry' | 'cleared' | string;
  capacity?: number;
  totalCount?: number;
  entries?: LogEntry[];
  entry?: LogEntry;
}

function levelBadgeClass(level: string): string {
  switch (level) {
    case 'Critical':
    case 'Error':
      return 'text-red-400';
    case 'Warning':
      return 'text-amber-400';
    case 'Information':
      return 'text-[var(--accent)]';
    case 'Debug':
      return 'text-sky-400';
    default:
      return 'text-zinc-400';
  }
}

function sniStatusClass(status: string): string {
  const lower = status.toLowerCase();
  if (lower.includes('drop') || lower.includes('block') || lower.includes('deny') || lower.includes('err')) {
    return 'text-rose-400';
  }
  if (lower.includes('ok') || lower.includes('open') || lower.includes('allow') || lower.includes('forward')) {
    return 'text-emerald-400';
  }
  return 'text-zinc-300';
}

export function LogsPage() {
  const [activeTab, setActiveTab] = useState<LogsTab>('sni');
  const [initialPrefs] = useState(() => loadLogsPreferences());

  // System logs state
  const [entries, setEntries] = useState<LogEntry[]>([]);
  const [totalCount, setTotalCount] = useState(0);
  const [capacity, setCapacity] = useState(32768);
  const [minLevel, setMinLevel] = useState<string>(initialPrefs.minLevel);
  const [search, setSearch] = useState(initialPrefs.search);
  const [live, setLive] = useState(initialPrefs.live);
  const [autoScroll, setAutoScroll] = useState(initialPrefs.autoScroll);
  const [wsState, setWsState] = useState<'connected' | 'connecting' | 'paused'>(
    initialPrefs.live ? 'connecting' : 'paused',
  );
  const [loadingLogs, setLoadingLogs] = useState(false);

  // SNI connections state (from Ingress status)
  const [ingressStatus, setIngressStatus] = useState<IngressStatusDto | null>(null);
  const [loadingSni, setLoadingSni] = useState(false);
  const [sniError, setSniError] = useState<string | null>(null);
  const [sniProtoFilter, setSniProtoFilter] = useState<'all' | 'tls' | 'http' | 'quic' | 'ech'>('all');
  const [selectedSniKey, setSelectedSniKey] = useState<string | null>(null);

  const listContainerRef = useRef<HTMLDivElement>(null);
  const wsRef = useRef<WebSocket | null>(null);
  const filterRef = useRef({ minLevel, search });

  useEffect(() => {
    filterRef.current = { minLevel, search };
    saveLogsPreferences({ minLevel, search, live, autoScroll });
  }, [minLevel, search, live, autoScroll]);

  const fetchLogs = useCallback(async () => {
    setLoadingLogs(true);
    try {
      const data = await api.getLogs({
        limit: MAX_DISPLAY_ENTRIES,
        level: minLevel,
        search: search.trim() || undefined,
      });
      setEntries([...data.entries].reverse());
      setTotalCount(data.totalCount);
      setCapacity(data.capacity);
    } catch {
      // Ignore network errors when backend is offline
    } finally {
      setLoadingLogs(false);
    }
  }, [minLevel, search]);

  const fetchSniConnections = useCallback(async (silent = false) => {
    if (!silent) setLoadingSni(true);
    try {
      const st = await api.getIngressStatus();
      setIngressStatus(st);
      setSniError(null);
    } catch (err) {
      setSniError(err instanceof Error ? err.message : 'Failed to load SNI connections.');
    } finally {
      if (!silent) setLoadingSni(false);
    }
  }, []);

  useEffect(() => {
    void fetchSniConnections(false);
    const timer = window.setInterval(() => {
      if (activeTab === 'sni') {
        void fetchSniConnections(true);
      }
    }, 2500);
    return () => window.clearInterval(timer);
  }, [activeTab, fetchSniConnections]);

  useEffect(() => {
    if (!live) {
      setWsState('paused');
      if (wsRef.current && wsRef.current.readyState <= WebSocket.OPEN) {
        wsRef.current.close();
      }
      wsRef.current = null;
      void fetchLogs();
      return;
    }

    let cancelled = false;
    let reconnectTimer: number | null = null;

    const connect = () => {
      if (cancelled) return;
      setWsState('connecting');

      const { minLevel: lvl, search: q } = filterRef.current;
      const qs = new URLSearchParams({
        level: lvl,
        search: q.trim(),
        limit: String(MAX_DISPLAY_ENTRIES),
      });
      const protocol = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
      const socket = new WebSocket(`${protocol}//${window.location.host}/api/logs/ws?${qs.toString()}`);
      wsRef.current = socket;

      socket.onopen = () => {
        if (!cancelled) {
          setWsState('connected');
        }
      };

      socket.onmessage = (event) => {
        if (cancelled) return;
        try {
          const msg = JSON.parse(String(event.data)) as LogWsMessage;
          if (msg.type === 'snapshot') {
            setEntries([...(msg.entries ?? [])].reverse());
            if (typeof msg.totalCount === 'number') setTotalCount(msg.totalCount);
            if (typeof msg.capacity === 'number') setCapacity(msg.capacity);
          } else if (msg.type === 'entry' && msg.entry) {
            const incoming = msg.entry;
            setEntries((prev) => [incoming, ...prev].slice(0, MAX_DISPLAY_ENTRIES));
            if (typeof msg.totalCount === 'number') setTotalCount(msg.totalCount);
          } else if (msg.type === 'cleared') {
            setEntries([]);
            setTotalCount(0);
          }
        } catch {
          // Ignore malformed log frames
        }
      };

      socket.onclose = () => {
        if (wsRef.current === socket) {
          wsRef.current = null;
        }
        if (!cancelled) {
          setWsState('connecting');
          reconnectTimer = window.setTimeout(connect, 1500);
        }
      };

      socket.onerror = () => {
        socket.close();
      };
    };

    connect();

    return () => {
      cancelled = true;
      if (reconnectTimer !== null) {
        window.clearTimeout(reconnectTimer);
      }
      if (wsRef.current && wsRef.current.readyState <= WebSocket.OPEN) {
        wsRef.current.close();
      }
      wsRef.current = null;
    };
  }, [live, fetchLogs]);

  useEffect(() => {
    if (!live) {
      const timer = window.setTimeout(() => {
        void fetchLogs();
      }, 150);
      return () => window.clearTimeout(timer);
    }

    const socket = wsRef.current;
    if (!socket || socket.readyState !== WebSocket.OPEN) return;

    const timer = window.setTimeout(() => {
      if (wsRef.current?.readyState === WebSocket.OPEN) {
        wsRef.current.send(
          JSON.stringify({
            type: 'filter',
            level: minLevel,
            search: search.trim(),
            limit: MAX_DISPLAY_ENTRIES,
          }),
        );
      }
    }, 150);

    return () => window.clearTimeout(timer);
  }, [minLevel, search, live, fetchLogs]);

  useEffect(() => {
    if (autoScroll && entries.length > 0 && listContainerRef.current) {
      listContainerRef.current.scrollTop = 0;
    }
  }, [entries.length, autoScroll]);

  const handleClear = async () => {
    try {
      await api.clearLogs();
      setEntries([]);
      setTotalCount(0);
    } catch {
      // Ignore errors
    }
  };

  const sniEvents = useMemo(() => {
    const raw = ingressStatus?.recentEvents ?? [];
    const q = search.trim().toLowerCase();
    return raw.filter((ev) => {
      if (sniProtoFilter === 'ech' && !ev.hasEch) return false;
      if (sniProtoFilter !== 'all' && sniProtoFilter !== 'ech' && ev.protocol.toLowerCase() !== sniProtoFilter) {
        return false;
      }
      if (!q) return true;
      const hay = `${ev.protocol} ${ev.hasEch ? 'ech' : ''} ${ev.client} ${ev.serverName ?? ''} ${ev.target} ${ev.rule} ${ev.status}`.toLowerCase();
      return hay.includes(q);
    });
  }, [ingressStatus, search, sniProtoFilter]);

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-hidden bg-[#1e1e1e]">
      {/* Sub-navigation & Filters Bar */}
      <div className="flex flex-wrap items-center justify-between gap-3 border-b border-[#2b2b2b] bg-[#181818] px-4 pt-2 sm:px-6">
        <div className="flex items-center gap-1" role="tablist" aria-label="Log views">
          <button
            type="button"
            role="tab"
            aria-selected={activeTab === 'sni'}
            onClick={() => setActiveTab('sni')}
            className={`border-b-2 px-3.5 py-2 text-xs transition ${
              activeTab === 'sni'
                ? 'border-[var(--accent)] font-semibold text-white'
                : 'border-transparent font-medium text-zinc-400 hover:text-white'
            }`}
          >
            SNI Connections
            <span className="ml-1.5 rounded bg-[#2a2d2e] px-1.5 py-0.5 font-mono text-[10px] text-zinc-300">
              {ingressStatus?.recentEvents.length ?? 0}
            </span>
          </button>
          <button
            type="button"
            role="tab"
            aria-selected={activeTab === 'system'}
            onClick={() => setActiveTab('system')}
            className={`border-b-2 px-3.5 py-2 text-xs transition ${
              activeTab === 'system'
                ? 'border-[var(--accent)] font-semibold text-white'
                : 'border-transparent font-medium text-zinc-400 hover:text-white'
            }`}
          >
            System Logs
            <span className="ml-1.5 rounded bg-[#2a2d2e] px-1.5 py-0.5 font-mono text-[10px] text-zinc-300">
              {totalCount.toLocaleString()}
            </span>
          </button>
        </div>

        <div className="flex flex-wrap items-center gap-2 pb-2">
          <div className="relative flex w-56 items-center">
            <Search className="pointer-events-none absolute left-2.5 h-3.5 w-3.5 text-zinc-400" aria-hidden="true" />
            <input
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder={activeTab === 'sni' ? 'Filter SNI or host...' : 'Filter logs...'}
              aria-label="Filter logs"
              className="ui-input pl-8 pr-7"
            />
            {search && (
              <button
                type="button"
                onClick={() => setSearch('')}
                aria-label="Clear search"
                className="btn-icon absolute right-1 p-0.5"
              >
                <X className="h-3 w-3" aria-hidden="true" />
              </button>
            )}
          </div>

          {activeTab === 'sni' ? (
            <>
              <select
                value={sniProtoFilter}
                onChange={(e) => setSniProtoFilter(e.target.value as typeof sniProtoFilter)}
                aria-label="Filter protocol"
                className="ui-input w-auto"
              >
                <option value="all">Proto: All</option>
                <option value="tls">Proto: TLS</option>
                <option value="quic">Proto: QUIC</option>
                <option value="http">Proto: HTTP</option>
                <option value="ech">Tag: ECH</option>
              </select>
              <button
                type="button"
                onClick={() => void fetchSniConnections(false)}
                disabled={loadingSni}
                className="btn-secondary"
              >
                <RefreshCw className={`h-3 w-3 ${loadingSni ? 'animate-spin' : ''}`} aria-hidden="true" />
                Reload
              </button>
            </>
          ) : (
            <>
              <select
                value={minLevel}
                onChange={(e) => setMinLevel(e.target.value)}
                aria-label="Minimum log level"
                className="ui-input w-auto"
              >
                {LOG_LEVELS.map((lvl) => (
                  <option key={lvl} value={lvl}>
                    {lvl}+
                  </option>
                ))}
              </select>

              <button
                type="button"
                onClick={() => setLive((v) => !v)}
                className={live ? 'btn-primary' : 'btn-secondary'}
              >
                {wsState === 'connected' ? 'WS Live' : wsState === 'connecting' ? 'Connecting...' : 'Live (Off)'}
              </button>

              <button
                type="button"
                onClick={() => setAutoScroll((v) => !v)}
                className={`btn-secondary ${autoScroll ? 'border-[var(--accent)] text-white' : 'text-zinc-400'}`}
              >
                Auto-scroll
              </button>

              <span className="hidden font-mono text-[11px] text-zinc-400 xl:inline">
                Stored: {totalCount.toLocaleString()} / {capacity.toLocaleString()}
              </span>

              <button
                type="button"
                onClick={() => void fetchLogs()}
                disabled={loadingLogs}
                className="btn-secondary"
              >
                <RefreshCw className={`h-3 w-3 ${loadingLogs ? 'animate-spin' : ''}`} aria-hidden="true" />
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
            </>
          )}
        </div>
      </div>

      {/* Content */}
      <main
        ref={listContainerRef}
        className="flex-1 overflow-y-auto p-4 sm:p-6"
      >
        {activeTab === 'sni' ? (
          <section className="space-y-3">
            {sniError && (
              <div className="rounded border border-red-700/60 bg-red-950/40 px-3 py-2 text-xs text-red-200">
                {sniError}
              </div>
            )}

            <div className="ui-card overflow-x-auto">
              <table className="w-full min-w-[720px] text-left font-mono text-xs">
                <thead className="border-b border-[#2b2b2b] bg-[#141414] text-[11px] text-zinc-400">
                  <tr>
                    <th className="px-3 py-2.5 font-medium">Time</th>
                    <th className="px-3 py-2.5 font-medium">Proto</th>
                    <th className="px-3 py-2.5 font-medium">Client</th>
                    <th className="px-3 py-2.5 font-medium">SNI Host</th>
                    <th className="px-3 py-2.5 font-medium">Target</th>
                    <th className="px-3 py-2.5 font-medium">Rule</th>
                    <th className="px-3 py-2.5 text-right font-medium">Status</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-[#252526]">
                  {loadingSni && !ingressStatus ? (
                    <tr>
                      <td colSpan={7} className="px-3 py-8 text-center text-zinc-400">
                        Loading recent SNI connections...
                      </td>
                    </tr>
                  ) : sniEvents.length === 0 ? (
                    <tr>
                      <td colSpan={7} className="px-3 py-8 text-center text-zinc-400">
                        {ingressStatus?.recentEvents.length
                          ? 'No SNI connections match the current filter.'
                          : 'No SNI connection events recorded yet.'}
                      </td>
                    </tr>
                  ) : (
                    sniEvents.map((ev, idx) => {
                      const clientIp = extractCleanIp(ev.client);
                      const targetIp = extractCleanIp(ev.target);
                      const rowKey = `${ev.timestampUtc}-${ev.client}-${ev.serverName ?? ''}-${idx}`;
                      const isExpanded = selectedSniKey === rowKey;
                      const hasInspectableIp = Boolean(clientIp || targetIp);
                      return (
                        <Fragment key={rowKey}>
                          <tr
                            onClick={() => {
                              if (!hasInspectableIp) return;
                              setSelectedSniKey((prev) => (prev === rowKey ? null : rowKey));
                            }}
                            className={`hover:bg-[#1f1f1f] ${hasInspectableIp ? 'cursor-pointer' : ''} ${
                              isExpanded ? 'bg-[#1f1f1f]' : ''
                            }`}
                          >
                            <td className="whitespace-nowrap px-3 py-2.5 text-[11px] text-zinc-400">
                              {new Date(ev.timestampUtc).toLocaleTimeString()}
                            </td>
                            <td className="whitespace-nowrap px-3 py-2.5">
                              <span className="uppercase text-[var(--accent)]">{ev.protocol}</span>
                              {ev.hasEch && (
                                <span className="ml-1.5 rounded border border-sky-700/60 bg-sky-950/40 px-1 text-[10px] text-sky-300">
                                  ECH
                                </span>
                              )}
                            </td>
                            <td className="px-3 py-2.5 text-zinc-300">
                              {clientIp ? (
                                <a
                                  href={buildIpLookupUrl(clientIp)}
                                  target="_blank"
                                  rel="noopener noreferrer"
                                  onClick={(e) => e.stopPropagation()}
                                  title={`Inspect ${clientIp} on Censys`}
                                  className="inline-flex items-center gap-1 hover:text-[var(--accent)] hover:underline"
                                >
                                  {ev.client}
                                  <ExternalLink className="h-2.5 w-2.5 opacity-70" aria-hidden="true" />
                                </a>
                              ) : (
                                ev.client
                              )}
                            </td>
                            <td className="px-3 py-2.5 font-medium text-white">
                              {ev.serverName ?? '<empty>'}
                            </td>
                            <td className="px-3 py-2.5 text-zinc-300">
                              {targetIp ? (
                                <a
                                  href={buildIpLookupUrl(targetIp)}
                                  target="_blank"
                                  rel="noopener noreferrer"
                                  onClick={(e) => e.stopPropagation()}
                                  title={`Inspect ${targetIp} on Censys`}
                                  className="inline-flex items-center gap-1 hover:text-[var(--accent)] hover:underline"
                                >
                                  {ev.target}
                                  <ExternalLink className="h-2.5 w-2.5 opacity-70" aria-hidden="true" />
                                </a>
                              ) : (
                                ev.target
                              )}
                            </td>
                            <td className="px-3 py-2.5 text-zinc-400">{ev.rule}</td>
                            <td className={`px-3 py-2.5 text-right font-medium ${sniStatusClass(ev.status)}`}>
                              {ev.status}
                            </td>
                          </tr>
                          {isExpanded && hasInspectableIp && (
                            <tr className="bg-[#161616]">
                              <td colSpan={7} className="px-4 py-3">
                                <div className="grid gap-3 md:grid-cols-2">
                                  {clientIp && (
                                    <div className="rounded border border-[#2a2a2a] bg-[#1a1a1a] p-2.5">
                                      <div className="flex items-center justify-between text-[11px] font-medium text-zinc-300">
                                        <span>Client: {clientIp}</span>
                                        <a
                                          href={buildIpLookupUrl(clientIp)}
                                          target="_blank"
                                          rel="noopener noreferrer"
                                          className="inline-flex items-center gap-1 text-[var(--accent)] hover:underline"
                                        >
                                          Censys
                                          <ExternalLink className="h-3 w-3" aria-hidden="true" />
                                        </a>
                                      </div>
                                      <IpIntelDetails ip={clientIp} />
                                    </div>
                                  )}
                                  {targetIp && (
                                    <div className="rounded border border-[#2a2a2a] bg-[#1a1a1a] p-2.5">
                                      <div className="flex items-center justify-between text-[11px] font-medium text-zinc-300">
                                        <span>Target: {targetIp}</span>
                                        <a
                                          href={buildIpLookupUrl(targetIp)}
                                          target="_blank"
                                          rel="noopener noreferrer"
                                          className="inline-flex items-center gap-1 text-[var(--accent)] hover:underline"
                                        >
                                          Censys
                                          <ExternalLink className="h-3 w-3" aria-hidden="true" />
                                        </a>
                                      </div>
                                      <IpIntelDetails ip={targetIp} />
                                    </div>
                                  )}
                                </div>
                              </td>
                            </tr>
                          )}
                        </Fragment>
                      );
                    })
                  )}
                </tbody>
              </table>
            </div>
          </section>
        ) : (
          <section className="ui-card space-y-1 p-3 font-mono text-xs">
            {loadingLogs && entries.length === 0 ? (
              <div className="p-4 text-zinc-400">Loading system logs...</div>
            ) : entries.length === 0 ? (
              <div className="p-4 text-zinc-400">
                No log entries matching current filters ({minLevel}+).
              </div>
            ) : (
              entries.map((entry) => (
                <div
                  key={entry.id}
                  className="rounded px-2 py-1 hover:bg-[#252526]"
                >
                  <div className="flex flex-wrap items-baseline gap-2">
                    <span className="shrink-0 text-[11px] text-zinc-400">
                      {new Date(entry.timestampUtc).toLocaleTimeString()}
                    </span>
                    <span className={`w-24 shrink-0 text-[11px] font-semibold ${levelBadgeClass(entry.level)}`}>
                      [{entry.level}]
                    </span>
                    <span className="shrink-0 text-[11px] text-zinc-400">
                      {entry.category}
                    </span>
                    <span className="min-w-0 break-words text-zinc-100">
                      {splitTextWithIps(entry.message).map((seg, idx) =>
                        seg.ip ? (
                          <a
                            key={`${entry.id}-${idx}-${seg.ip}`}
                            href={buildIpLookupUrl(seg.ip)}
                            target="_blank"
                            rel="noopener noreferrer"
                            title={`Inspect ${seg.ip} on Censys`}
                            className="inline-flex items-center gap-0.5 rounded bg-[#2a2d2e] px-1 text-sky-300 underline decoration-sky-500/50 underline-offset-2 transition hover:bg-[#33383a] hover:text-white"
                          >
                            {seg.text}
                            <ExternalLink className="h-2.5 w-2.5 shrink-0 opacity-75" aria-hidden="true" />
                          </a>
                        ) : (
                          <span key={`${entry.id}-${idx}`}>{seg.text}</span>
                        ),
                      )}
                    </span>
                  </div>
                  {entry.exception && (
                    <pre className="mt-1 overflow-x-auto whitespace-pre-wrap rounded bg-[#141414] p-2 text-[11px] text-red-300">
                      {entry.exception}
                    </pre>
                  )}
                </div>
              ))
            )}
          </section>
        )}
      </main>
    </div>
  );
}
