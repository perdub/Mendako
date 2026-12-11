import { useCallback, useEffect, useRef, useState } from 'react';
import { RefreshCw, Search, Trash2 } from 'lucide-react';
import { api, type LogEntry } from '../api/client';

const LOG_LEVELS = ['Trace', 'Debug', 'Information', 'Warning', 'Error', 'Critical'] as const;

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
  const [entries, setEntries] = useState<LogEntry[]>([]);
  const [totalCount, setTotalCount] = useState(0);
  const [capacity, setCapacity] = useState(32768);
  const [minLevel, setMinLevel] = useState<string>('Information');
  const [search, setSearch] = useState('');
  const [live, setLive] = useState(true);
  const [loading, setLoading] = useState(false);

  const listEndRef = useRef<HTMLDivElement>(null);

  const fetchLogs = useCallback(async () => {
    setLoading(true);
    try {
      const data = await api.getLogs({
        limit: 1000,
        level: minLevel,
        search: search.trim() || undefined,
      });
      setEntries(data.entries);
      setTotalCount(data.totalCount);
      setCapacity(data.capacity);
    } catch {
      // Ignore network errors when backend is offline
    } finally {
      setLoading(false);
    }
  }, [minLevel, search]);

  useEffect(() => {
    void fetchLogs();
  }, [fetchLogs]);

  useEffect(() => {
    if (!live) return;
    const timer = window.setInterval(() => {
      void fetchLogs();
    }, 2000);
    return () => window.clearInterval(timer);
  }, [live, fetchLogs]);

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
            Live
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

      <div className="min-h-0 flex-1 overflow-y-auto p-3 font-mono text-xs">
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
                    {entry.message}
                  </span>
                </div>
                {entry.exception && (
                  <pre className="mt-1 overflow-x-auto whitespace-pre-wrap rounded bg-[#181818] p-2 text-[11px] text-red-300">
                    {entry.exception}
                  </pre>
                )}
              </div>
            ))}
            <div ref={listEndRef} />
          </div>
        )}
      </div>
    </div>
  );
}
