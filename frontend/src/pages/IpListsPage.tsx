import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  CheckCircle2,
  Loader2,
  Network,
  Plus,
  RefreshCw,
  Save,
  Search,
  Trash2,
  XCircle,
} from 'lucide-react';
import { api, type IpListDto } from '../api/client';

interface IpListsPageProps {
  onListsChanged?: () => Promise<void> | void;
}

function formatDateTime(value?: string | null): string {
  if (!value) return 'Never';
  const d = new Date(value);
  if (Number.isNaN(d.getTime())) return 'Never';
  return d.toLocaleString();
}

function renderHighlightedLine(line: string, index: number) {
  const hashIdx = line.indexOf('#');
  const codePart = hashIdx >= 0 ? line.slice(0, hashIdx) : line;
  const commentPart = hashIdx >= 0 ? line.slice(hashIdx) : '';
  const trimmed = codePart.trim();

  let codeClass = 'text-zinc-200';
  if (trimmed.startsWith('!')) {
    codeClass = 'text-rose-400';
  } else if (trimmed.startsWith('@')) {
    codeClass = 'text-violet-400';
  } else if (trimmed.startsWith('http://') || trimmed.startsWith('https://')) {
    codeClass = 'text-sky-400';
  }

  return (
    <div key={index} className="min-h-[1.35rem] whitespace-pre">
      {codePart && <span className={codeClass}>{codePart}</span>}
      {commentPart && <span className="text-zinc-500">{commentPart}</span>}
      {!codePart && !commentPart && '\u200B'}
    </div>
  );
}

export function IpListsPage({ onListsChanged }: IpListsPageProps) {
  const [lists, setLists] = useState<IpListDto[]>([]);
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [refreshingId, setRefreshingId] = useState<string | null>(null);
  const [refreshingAll, setRefreshingAll] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [success, setSuccess] = useState<string | null>(null);

  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [search, setSearch] = useState('');

  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [enabled, setEnabled] = useState(true);
  const [autoRefreshEnabled, setAutoRefreshEnabled] = useState(true);
  const [refreshIntervalHours, setRefreshIntervalHours] = useState(4);
  const [rawContent, setRawContent] = useState('');

  const [testIp, setTestIp] = useState('');
  const [testResult, setTestResult] = useState<{ ip: string; matched: boolean } | null>(null);
  const [testing, setTesting] = useState(false);

  const [newName, setNewName] = useState('');
  const [creating, setCreating] = useState(false);

  const highlightRef = useRef<HTMLDivElement>(null);

  const syncForm = useCallback((list: IpListDto | null) => {
    setTestResult(null);
    if (!list) {
      setName('');
      setDescription('');
      setEnabled(true);
      setAutoRefreshEnabled(true);
      setRefreshIntervalHours(4);
      setRawContent('');
      return;
    }
    setName(list.name);
    setDescription(list.description ?? '');
    setEnabled(list.enabled);
    setAutoRefreshEnabled(list.autoRefreshEnabled);
    setRefreshIntervalHours(list.refreshIntervalHours);
    setRawContent(list.rawContent ?? '');
  }, []);

  const loadLists = useCallback(async (keepId?: string | null) => {
    setLoading(true);
    setError(null);
    try {
      const data = await api.getIpLists();
      setLists(data);
      const targetId = keepId !== undefined ? keepId : selectedId;
      const found = targetId ? data.find((l) => l.id === targetId) ?? null : null;
      if (found) {
        setSelectedId(found.id);
        syncForm(found);
      } else if (data.length > 0) {
        setSelectedId(data[0].id);
        syncForm(data[0]);
      } else {
        setSelectedId(null);
        syncForm(null);
      }
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to load IP lists.');
    } finally {
      setLoading(false);
    }
  }, [selectedId, syncForm]);

  useEffect(() => {
    void loadLists(null);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const selectedList = useMemo(
    () => lists.find((l) => l.id === selectedId) ?? null,
    [lists, selectedId],
  );

  const filteredLists = useMemo(() => {
    const q = search.trim().toLowerCase();
    if (!q) return lists;
    return lists.filter(
      (l) =>
        l.name.toLowerCase().includes(q)
        || (l.description ?? '').toLowerCase().includes(q),
    );
  }, [lists, search]);

  const highlightedLines = useMemo(() => rawContent.split('\n'), [rawContent]);

  const handleSelect = (list: IpListDto) => {
    setSelectedId(list.id);
    setError(null);
    setSuccess(null);
    syncForm(list);
  };

  const handleCreate = async (e: React.FormEvent) => {
    e.preventDefault();
    const trimmed = newName.trim();
    if (!trimmed) return;
    setCreating(true);
    setError(null);
    setSuccess(null);
    try {
      const created = await api.createIpList({
        name: trimmed,
        description: '',
        enabled: true,
        autoRefreshEnabled: true,
        refreshIntervalHours: 4,
        rawContent: '# IPv4 / IPv6 single IPs, CIDRs, ranges, @ListName, https://..., !exclude\n',
      });
      setNewName('');
      await loadLists(created.id);
      await onListsChanged?.();
      setSuccess(`Created IP list "${created.name}".`);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to create IP list.');
    } finally {
      setCreating(false);
    }
  };

  const handleSave = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!selectedList) return;
    setSaving(true);
    setError(null);
    setSuccess(null);
    try {
      const updated = await api.updateIpList(selectedList.id, {
        name: name.trim(),
        description: description.trim(),
        enabled,
        autoRefreshEnabled,
        refreshIntervalHours,
        rawContent,
      });
      setLists((prev) => prev.map((l) => (l.id === updated.id ? updated : l)));
      syncForm(updated);
      await onListsChanged?.();
      setSuccess(`Saved "${updated.name}" (${updated.runtimeRangeCount} merged ranges).`);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to save IP list.');
    } finally {
      setSaving(false);
    }
  };

  const handleDelete = async () => {
    if (!selectedList) return;
    setError(null);
    setSuccess(null);
    try {
      await api.deleteIpList(selectedList.id);
      const remaining = lists.filter((l) => l.id !== selectedList.id);
      setLists(remaining);
      const next = remaining[0] ?? null;
      setSelectedId(next?.id ?? null);
      syncForm(next);
      await onListsChanged?.();
      setSuccess(`Deleted "${selectedList.name}".`);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to delete IP list.');
    }
  };

  const handleRefreshOne = async () => {
    if (!selectedList) return;
    setRefreshingId(selectedList.id);
    setError(null);
    setSuccess(null);
    try {
      const updated = await api.refreshIpList(selectedList.id);
      setLists((prev) => prev.map((l) => (l.id === updated.id ? updated : l)));
      syncForm(updated);
      setSuccess(`Refreshed "${updated.name}".`);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to refresh IP list.');
    } finally {
      setRefreshingId(null);
    }
  };

  const handleRefreshAll = async () => {
    setRefreshingAll(true);
    setError(null);
    setSuccess(null);
    try {
      const updated = await api.refreshAllIpLists();
      setLists(updated);
      const found = selectedId ? updated.find((l) => l.id === selectedId) ?? null : null;
      if (found) syncForm(found);
      setSuccess('Refreshed all IP lists.');
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to refresh IP lists.');
    } finally {
      setRefreshingAll(false);
    }
  };

  const handleTest = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!selectedList || !testIp.trim()) return;
    setTesting(true);
    setError(null);
    try {
      const res = await api.testIpList(selectedList.id, testIp.trim());
      setTestResult(res);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to test IP.');
    } finally {
      setTesting(false);
    }
  };

  return (
    <div className="flex h-full min-h-0 flex-col bg-[#121212] text-zinc-100 md:flex-row">
      {/* Left sidebar list */}
      <aside className="flex w-full shrink-0 flex-col border-b border-[#262626] bg-[#151515] md:w-72 md:border-b-0 md:border-r">
        <div className="border-b border-[#262626] p-3">
          <div className="mb-2 flex items-center justify-between">
            <div className="flex items-center gap-2 text-xs font-semibold uppercase tracking-wider text-zinc-400">
              <Network className="h-3.5 w-3.5 text-accent" />
              <span>IP Lists</span>
            </div>
            <button
              type="button"
              onClick={handleRefreshAll}
              disabled={refreshingAll}
              title="Refresh all IP lists"
              className="rounded p-1 text-zinc-400 hover:bg-[#242424] hover:text-white disabled:opacity-50"
            >
              <RefreshCw className={`h-3.5 w-3.5 ${refreshingAll ? 'animate-spin' : ''}`} />
            </button>
          </div>

          <div className="relative">
            <Search className="pointer-events-none absolute left-2.5 top-2 h-3.5 w-3.5 text-zinc-500" />
            <input
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Filter lists..."
              className="w-full rounded border border-[#2b2b2b] bg-[#111111] py-1.5 pl-8 pr-2 text-xs text-zinc-200 placeholder-zinc-500 focus:border-accent focus:outline-none"
            />
          </div>

          <form onSubmit={handleCreate} className="mt-2 flex gap-1.5">
            <input
              type="text"
              value={newName}
              onChange={(e) => setNewName(e.target.value)}
              placeholder="New list name..."
              className="min-w-0 flex-1 rounded border border-[#2b2b2b] bg-[#111111] px-2 py-1 text-xs text-zinc-200 placeholder-zinc-500 focus:border-accent focus:outline-none"
            />
            <button
              type="submit"
              disabled={creating || !newName.trim()}
              className="inline-flex items-center gap-1 rounded bg-accent px-2.5 py-1 text-xs font-medium text-white hover:brightness-110 disabled:opacity-50"
            >
              <Plus className="h-3.5 w-3.5" />
            </button>
          </form>
        </div>

        <div className="min-h-0 flex-1 divide-y divide-[#222222] overflow-y-auto">
          {loading ? (
            <div className="flex items-center justify-center p-6 text-xs text-zinc-500">
              <Loader2 className="mr-2 h-3.5 w-3.5 animate-spin" /> Loading...
            </div>
          ) : filteredLists.length === 0 ? (
            <div className="p-4 text-xs text-zinc-500">No IP lists yet.</div>
          ) : (
            filteredLists.map((list) => {
              const active = list.id === selectedId;
              return (
                <button
                  key={list.id}
                  type="button"
                  onClick={() => handleSelect(list)}
                  className={`flex w-full flex-col gap-0.5 px-3 py-2.5 text-left transition-colors ${
                    active ? 'bg-[#222222] text-white' : 'text-zinc-300 hover:bg-[#1c1c1c]'
                  }`}
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="truncate text-xs font-medium">{list.name}</span>
                    <span
                      className={`shrink-0 rounded px-1.5 py-0.5 font-mono text-[10px] ${
                        list.enabled ? 'bg-emerald-500/15 text-emerald-400' : 'bg-zinc-700/40 text-zinc-400'
                      }`}
                    >
                      {list.runtimeRangeCount}
                    </span>
                  </div>
                  <div className="truncate text-[11px] text-zinc-500">
                    {list.lastEntryCount} entries
                    {list.urls.length > 0 ? ` · ${list.urls.length} URL` : ''}
                  </div>
                </button>
              );
            })
          )}
        </div>
      </aside>

      {/* Main editor */}
      <main className="flex min-h-0 flex-1 flex-col overflow-y-auto">
        {!selectedList ? (
          <div className="p-6">
            <div className="rounded border border-[#2b2b2b] bg-[#181818] p-6 text-xs text-zinc-400">
              <div className="text-sm font-semibold text-white">Virtual IP Lists (IPv4 &amp; IPv6)</div>
              <p className="mt-2">
                Create or select an IP list to manage single addresses, CIDRs, ranges, external feeds, nested lists, and exclusions.
                Lookups compile into merged non-overlapping intervals with O(log N) binary search.
              </p>
              <pre className="mt-3 rounded border border-[#2b2b2b] bg-[#141414] p-3 font-mono text-[11px] text-zinc-300">
{`# [Single IPs, CIDRs & Ranges]
10.0.0.0/8
192.168.1.10-192.168.1.50
2001:db8::/32
2a12:bec4::1-2a12:bec4::ff

# [Nested Lists & Exclusions]
@OfficeSubnets
!10.0.0.5
!@TrustedServers`}
              </pre>
            </div>
          </div>
        ) : (
          <form onSubmit={handleSave} className="flex min-h-0 flex-1 flex-col space-y-4 p-6">
            {error && (
              <div className="rounded border border-rose-500/40 bg-rose-500/10 px-3 py-2 text-xs text-rose-300">
                {error}
              </div>
            )}
            {success && (
              <div className="rounded border border-emerald-500/40 bg-emerald-500/10 px-3 py-2 text-xs text-emerald-300">
                {success}
              </div>
            )}

            <section className="rounded border border-[#2b2b2b] bg-[#181818] p-4">
              <div className="flex flex-wrap items-start justify-between gap-3">
                <div className="grid flex-1 gap-3 sm:grid-cols-2">
                  <label className="space-y-1">
                    <span className="text-[11px] text-zinc-400">Name</span>
                    <input
                      type="text"
                      value={name}
                      onChange={(e) => setName(e.target.value)}
                      className="w-full rounded border border-[#2b2b2b] bg-[#111111] px-2.5 py-1.5 text-xs text-white focus:border-accent focus:outline-none"
                    />
                  </label>
                  <label className="space-y-1">
                    <span className="text-[11px] text-zinc-400">Description</span>
                    <input
                      type="text"
                      value={description}
                      onChange={(e) => setDescription(e.target.value)}
                      className="w-full rounded border border-[#2b2b2b] bg-[#111111] px-2.5 py-1.5 text-xs text-white focus:border-accent focus:outline-none"
                    />
                  </label>
                </div>

                <div className="flex flex-wrap items-center gap-2">
                  <button
                    type="button"
                    onClick={handleRefreshOne}
                    disabled={refreshingId === selectedList.id}
                    className="inline-flex items-center gap-1.5 rounded border border-[#333333] bg-[#202020] px-2.5 py-1.5 text-xs text-zinc-200 hover:bg-[#2a2a2a] disabled:opacity-50"
                  >
                    <RefreshCw className={`h-3.5 w-3.5 ${refreshingId === selectedList.id ? 'animate-spin' : ''}`} />
                    Refresh
                  </button>
                  <button
                    type="submit"
                    disabled={saving}
                    className="inline-flex items-center gap-1.5 rounded bg-accent px-3 py-1.5 text-xs font-medium text-white hover:brightness-110 disabled:opacity-50"
                  >
                    {saving ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Save className="h-3.5 w-3.5" />}
                    Save
                  </button>
                  <button
                    type="button"
                    onClick={handleDelete}
                    className="inline-flex items-center gap-1.5 rounded border border-rose-500/40 bg-rose-500/10 px-2.5 py-1.5 text-xs text-rose-300 hover:bg-rose-500/20"
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                  </button>
                </div>
              </div>

              <div className="mt-3 flex flex-wrap items-center gap-4 border-t border-[#262626] pt-3 text-xs text-zinc-300">
                <label className="inline-flex items-center gap-2">
                  <input
                    type="checkbox"
                    checked={enabled}
                    onChange={(e) => setEnabled(e.target.checked)}
                    className="accent-accent"
                  />
                  Enabled
                </label>
                <label className="inline-flex items-center gap-2">
                  <input
                    type="checkbox"
                    checked={autoRefreshEnabled}
                    onChange={(e) => setAutoRefreshEnabled(e.target.checked)}
                    className="accent-accent"
                  />
                  Auto-refresh URLs
                </label>
                <label className="inline-flex items-center gap-2">
                  <span className="text-zinc-400">Interval (h)</span>
                  <input
                    type="number"
                    min={1}
                    max={24}
                    value={refreshIntervalHours}
                    onChange={(e) => setRefreshIntervalHours(Number(e.target.value) || 4)}
                    className="w-16 rounded border border-[#2b2b2b] bg-[#111111] px-2 py-0.5 text-xs text-white"
                  />
                </label>
                <span className="ml-auto font-mono text-[11px] text-zinc-500">
                  {selectedList.runtimeRangeCount} merged ranges · Updated {formatDateTime(selectedList.lastRefreshedAtUtc)}
                </span>
              </div>
              {selectedList.lastError && (
                <div className="mt-2 rounded bg-amber-500/10 px-2.5 py-1.5 text-[11px] text-amber-300">
                  {selectedList.lastError}
                </div>
              )}
            </section>

            {/* Quick IP lookup tester */}
            <section className="rounded border border-[#2b2b2b] bg-[#181818] p-3">
              <div className="flex flex-wrap items-center gap-2">
                <span className="text-[11px] font-medium text-zinc-400">Test IPv4 / IPv6:</span>
                <input
                  type="text"
                  value={testIp}
                  onChange={(e) => setTestIp(e.target.value)}
                  onKeyDown={(e) => {
                    if (e.key === 'Enter') {
                      e.preventDefault();
                      void handleTest(e as unknown as React.FormEvent);
                    }
                  }}
                  placeholder="10.0.0.42 or 2001:db8::1"
                  className="min-w-[220px] flex-1 rounded border border-[#2b2b2b] bg-[#111111] px-2.5 py-1 font-mono text-xs text-white placeholder-zinc-500 focus:border-accent focus:outline-none"
                />
                <button
                  type="button"
                  onClick={handleTest}
                  disabled={testing || !testIp.trim()}
                  className="rounded border border-[#333333] bg-[#222222] px-3 py-1 text-xs text-zinc-200 hover:bg-[#2c2c2c] disabled:opacity-50"
                >
                  {testing ? 'Checking...' : 'Check'}
                </button>
                {testResult && (
                  <span
                    className={`inline-flex items-center gap-1 rounded px-2 py-1 font-mono text-[11px] ${
                      testResult.matched
                        ? 'bg-emerald-500/15 text-emerald-300'
                        : 'bg-zinc-700/40 text-zinc-300'
                    }`}
                  >
                    {testResult.matched ? (
                      <CheckCircle2 className="h-3.5 w-3.5" />
                    ) : (
                      <XCircle className="h-3.5 w-3.5" />
                    )}
                    {testResult.ip}: {testResult.matched ? 'MATCH' : 'NO MATCH'}
                  </span>
                )}
              </div>
            </section>

            {/* Unified syntax-highlighted editor */}
            <section className="flex min-h-[320px] flex-1 flex-col rounded border border-[#2b2b2b] bg-[#181818]">
              <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#262626] px-3 py-2 text-[11px] text-zinc-400">
                <span>Entries (IP, CIDR, start-end range, @ListName, https://..., !exclude, # comment)</span>
                <div className="flex items-center gap-3 font-mono text-[10px]">
                  <span className="text-sky-400">URL</span>
                  <span className="text-violet-400">@List</span>
                  <span className="text-rose-400">!Exclude</span>
                  <span className="text-zinc-500">#Comment</span>
                </div>
              </div>
              <div className="relative min-h-[280px] flex-1 overflow-hidden bg-[#111111]">
                <div
                  ref={highlightRef}
                  aria-hidden="true"
                  className="pointer-events-none absolute inset-0 overflow-hidden p-3 font-mono text-xs leading-[1.35rem]"
                >
                  {highlightedLines.map((line, idx) => renderHighlightedLine(line, idx))}
                </div>
                <textarea
                  value={rawContent}
                  onChange={(e) => setRawContent(e.target.value)}
                  onScroll={(e) => {
                    if (highlightRef.current) {
                      highlightRef.current.scrollTop = e.currentTarget.scrollTop;
                      highlightRef.current.scrollLeft = e.currentTarget.scrollLeft;
                    }
                  }}
                  spellCheck={false}
                  className="absolute inset-0 h-full w-full resize-none bg-transparent p-3 font-mono text-xs leading-[1.35rem] text-transparent caret-white focus:outline-none"
                />
              </div>
            </section>
          </form>
        )}
      </main>
    </div>
  );
}
