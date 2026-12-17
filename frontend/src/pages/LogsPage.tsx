import { useCallback, useEffect, useRef, useState } from 'react';
import { ExternalLink, RefreshCw, Search, Trash2 } from 'lucide-react';
import { api, type LogEntry } from '../api/client';
import { loadLogsPreferences, saveLogsPreferences } from '../settings/storage';
import { buildIpLookupUrl, splitTextWithIps } from '../utils/ipLookup';

const LOG_LEVELS = ['Trace', 'Debug', 'Information', 'Warning', 'Error', 'Critical'] as const;
const MAX_DISPLAY_ENTRIES = 1000;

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
      return 'text-zinc-500';
  }
}

export function LogsPage() {
  const [initialPrefs] = useState(() => loadLogsPreferences());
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
  const [loading, setLoading] = useState(false);

  const listContainerRef = useRef<HTMLDivElement>(null);
  const wsRef = useRef<WebSocket | null>(null);
  const filterRef = useRef({ minLevel, search });

  useEffect(() => {
    filterRef.current = { minLevel, search };
    saveLogsPreferences({ minLevel, search, live, autoScroll });
  }, [minLevel, search, live, autoScroll]);

  const fetchLogs = useCallback(async () => {
    setLoading(true);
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
      setLoading(false);
    }
  }, [minLevel, search]);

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
  }, [live]);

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

  return (
    <div className="flex min-h-0 flex-1 flex-col bg-[#1e1e1e]">
      <div className="flex flex-wrap items-center justify-between gap-3 border-b border-[#2b2b2b] bg-[#181818] px-4 py-2.5">
        <div className="flex flex-wrap items-center gap-2">
          <div className="flex items-center gap-2 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 focus-within:border-[var(--accent)]">
            <Search className="h-3.5 w-3.5 text-zinc-400" />
            <input
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Filter logs..."
              className="w-52 bg-transparent text-xs text-white placeholder-zinc-500 focus:outline-none"
            />
          </div>

          <select
            value={minLevel}
            onChange={(e) => setMinLevel(e.target.value)}
            className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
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
            className={`rounded border px-2.5 py-1.5 text-xs font-medium transition ${
              live
                ? 'border-[var(--accent)] bg-[var(--accent)] text-[var(--accent-fg)]'
                : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400 hover:text-white'
            }`}
          >
            {wsState === 'connected' ? 'WS Live' : wsState === 'connecting' ? 'Connecting...' : 'Live (Off)'}
          </button>

          <button
            type="button"
            onClick={() => setAutoScroll((v) => !v)}
            className={`rounded border px-2.5 py-1.5 text-xs transition ${
              autoScroll
                ? 'border-[var(--accent)] text-white'
                : 'border-[#3c3c3c] text-zinc-400 hover:text-white'
            }`}
          >
            Auto-scroll
          </button>
        </div>

        <div className="flex items-center gap-2">
          <span className="font-mono text-[11px] text-zinc-500">
            Stored: {totalCount.toLocaleString()} / {capacity.toLocaleString()}
          </span>

          <button
            type="button"
            onClick={() => void fetchLogs()}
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

      <div ref={listContainerRef} className="min-h-0 flex-1 overflow-y-auto p-3 font-mono text-xs">
        {entries.length === 0 ? (
          <div className="p-4 text-zinc-500">No log entries matching current filters.</div>
        ) : (
          <div className="space-y-1">
            {entries.map((entry) => (
              <div
                key={entry.id}
                className="rounded px-2 py-1 hover:bg-[#252526]"
              >
                <div className="flex flex-wrap items-baseline gap-2">
                  <span className="shrink-0 text-[11px] text-zinc-500">
                    {new Date(entry.timestampUtc).toLocaleTimeString()}
                  </span>
                  <span className={`w-20 shrink-0 text-[11px] font-semibold ${levelBadgeClass(entry.level)}`}>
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
                          <ExternalLink className="h-2.5 w-2.5 shrink-0 opacity-75" />
                        </a>
                      ) : (
                        <span key={`${entry.id}-${idx}`}>{seg.text}</span>
                      ),
                    )}
                  </span>
                </div>
                {entry.exception && (
                  <pre className="mt-1 overflow-x-auto whitespace-pre-wrap rounded bg-[#181818] p-2 text-[11px] text-red-300">
                    {entry.exception}
                  </pre>
                )}
              </div>
            ))}
          </div>
        )}
      </div>
    </div>
  );
}
