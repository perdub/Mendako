import { useCallback, useEffect, useMemo, useState } from 'react';
import {
  AlertCircle,
  CheckCircle2,
  Link2,
  ListFilter,
  Plus,
  RefreshCw,
  Save,
  Search,
  Trash2,
} from 'lucide-react';
import { api, type DomainListDto } from '../api/client';

interface DomainListsPageProps {
  onListsChanged?: () => Promise<void> | void;
}

function splitLines(raw: string): string[] {
  return raw
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter((line) => line.length > 0);
}

export function DomainListsPage({ onListsChanged }: DomainListsPageProps) {
  const [lists, setLists] = useState<DomainListDto[]>([]);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [refreshingId, setRefreshingId] = useState<string | null>(null);
  const [status, setStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // Create form
  const [newName, setNewName] = useState('');
  const [newDescription, setNewDescription] = useState('');

  // Edit form
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [enabled, setEnabled] = useState(true);
  const [matchSubdomains, setMatchSubdomains] = useState(true);
  const [autoRefreshEnabled, setAutoRefreshEnabled] = useState(true);
  const [refreshIntervalHours, setRefreshIntervalHours] = useState(4);
  const [urlsText, setUrlsText] = useState('');
  const [domainsText, setDomainsText] = useState('');
  const [excludeText, setExcludeText] = useState('');
  const [referencedListIds, setReferencedListIds] = useState<string[]>([]);

  // Domain tester
  const [testDomainInput, setTestDomainInput] = useState('');
  const [testResult, setTestResult] = useState<{ domain: string; matched: boolean } | null>(null);

  const loadLists = useCallback(async () => {
    setLoading(true);
    try {
      const data = await api.getDomainLists();
      setLists(data);
      setSelectedId((prev) =>
        prev && data.some((l) => l.id === prev) ? prev : (data[0]?.id ?? null),
      );
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to load domain lists.',
      });
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void loadLists();
  }, [loadLists]);

  const selectedList = useMemo(
    () => lists.find((l) => l.id === selectedId) ?? null,
    [lists, selectedId],
  );

  useEffect(() => {
    if (!selectedList) return;
    setName(selectedList.name);
    setDescription(selectedList.description);
    setEnabled(selectedList.enabled);
    setMatchSubdomains(selectedList.matchSubdomains);
    setAutoRefreshEnabled(selectedList.autoRefreshEnabled);
    setRefreshIntervalHours(selectedList.refreshIntervalHours);
    setUrlsText(selectedList.urls.join('\n'));
    setDomainsText(selectedList.domains.join('\n'));
    setExcludeText(selectedList.excludeDomains.join('\n'));
    setReferencedListIds(selectedList.referencedListIds);
    setTestResult(null);
  }, [selectedList]);

  const handleCreate = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!newName.trim()) return;
    setStatus(null);
    setSaving(true);
    try {
      const created = await api.createDomainList({
        name: newName.trim(),
        description: newDescription.trim(),
        enabled: true,
        matchSubdomains: true,
        refreshIntervalHours: 4,
        autoRefreshEnabled: true,
        urls: [],
        domains: [],
        excludeDomains: [],
        referencedListIds: [],
      });
      setNewName('');
      setNewDescription('');
      await loadLists();
      setSelectedId(created.id);
      await onListsChanged?.();
      setStatus({ ok: true, text: `Created virtual list '${created.name}'.` });
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to create list.',
      });
    } finally {
      setSaving(false);
    }
  };

  const handleSave = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!selectedList || !name.trim()) return;
    setStatus(null);
    setSaving(true);
    try {
      const updated = await api.updateDomainList(selectedList.id, {
        name: name.trim(),
        description: description.trim(),
        enabled,
        matchSubdomains,
        refreshIntervalHours: Math.min(24, Math.max(1, refreshIntervalHours || 4)),
        autoRefreshEnabled,
        urls: splitLines(urlsText),
        domains: splitLines(domainsText),
        excludeDomains: splitLines(excludeText),
        referencedListIds,
      });
      await loadLists();
      setSelectedId(updated.id);
      await onListsChanged?.();
      setStatus({
        ok: true,
        text: `Saved '${updated.name}' (${updated.compiledDomainCount} rules compiled).`,
      });
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save list.',
      });
    } finally {
      setSaving(false);
    }
  };

  const handleDelete = async () => {
    if (!selectedList) return;
    if (!window.confirm(`Delete virtual list '${selectedList.name}'?`)) return;
    setStatus(null);
    try {
      await api.deleteDomainList(selectedList.id);
      await loadLists();
      await onListsChanged?.();
      setStatus({ ok: true, text: `Deleted list '${selectedList.name}'.` });
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete list.',
      });
    }
  };

  const handleRefreshOne = async () => {
    if (!selectedList) return;
    setRefreshingId(selectedList.id);
    setStatus(null);
    try {
      const refreshed = await api.refreshDomainList(selectedList.id);
      await loadLists();
      await onListsChanged?.();
      setStatus({
        ok: !refreshed.lastError,
        text: refreshed.lastError
          ? `Refreshed with errors: ${refreshed.lastError}`
          : `Refreshed '${refreshed.name}': ${refreshed.compiledDomainCount} rules compiled.`,
      });
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to refresh list.',
      });
    } finally {
      setRefreshingId(null);
    }
  };

  const handleRefreshAll = async () => {
    setRefreshingId('all');
    setStatus(null);
    try {
      const updated = await api.refreshAllDomainLists();
      setLists(updated);
      await onListsChanged?.();
      setStatus({ ok: true, text: `Refreshed ${updated.length} domain list(s).` });
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to refresh lists.',
      });
    } finally {
      setRefreshingId(null);
    }
  };

  const handleTestDomain = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!selectedList || !testDomainInput.trim()) return;
    try {
      const res = await api.testDomainList(selectedList.id, testDomainInput.trim());
      setTestResult(res);
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to test domain.',
      });
    }
  };

  const toggleReferencedList = (otherId: string) => {
    setReferencedListIds((prev) =>
      prev.includes(otherId) ? prev.filter((id) => id !== otherId) : [...prev, otherId],
    );
  };

  const otherLists = useMemo(
    () => lists.filter((l) => l.id !== selectedId),
    [lists, selectedId],
  );

  return (
    <div className="flex flex-1 overflow-hidden bg-[#1e1e1e]">
      {/* Left sidebar: Domain Lists */}
      <aside className="flex w-80 shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818]">
        <div className="flex items-center justify-between border-b border-[#2b2b2b] px-4 py-3">
          <div className="flex items-center gap-2 text-xs font-semibold text-white">
            <ListFilter className="h-4 w-4 text-[var(--accent)]" />
            Virtual Lists ({lists.length})
          </div>
          <div className="flex items-center gap-1">
            <button
              type="button"
              onClick={() => void handleRefreshAll()}
              disabled={refreshingId === 'all' || lists.length === 0}
              className="inline-flex items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-[11px] text-zinc-300 hover:border-white hover:text-white disabled:opacity-40"
              title="Download and rebuild all lists"
            >
              <RefreshCw
                className={`h-3 w-3 ${refreshingId === 'all' ? 'animate-spin' : ''}`}
              />
              Sync
            </button>
            <button
              type="button"
              onClick={() => void loadLists()}
              className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
              title="Reload"
            >
              <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} />
            </button>
          </div>
        </div>

        <form onSubmit={handleCreate} className="space-y-2 border-b border-[#2b2b2b] p-3">
          <input
            type="text"
            value={newName}
            onChange={(e) => setNewName(e.target.value)}
            placeholder="List name (e.g. Ads & Trackers)"
            className="w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
          />
          <input
            type="text"
            value={newDescription}
            onChange={(e) => setNewDescription(e.target.value)}
            placeholder="Description (optional)"
            className="w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-zinc-200 placeholder-zinc-500 focus:border-zinc-500 focus:outline-none"
          />
          <button
            type="submit"
            disabled={!newName.trim() || saving}
            className="flex w-full items-center justify-center gap-1.5 rounded bg-[var(--accent)] px-3 py-1.5 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-40"
          >
            <Plus className="h-3.5 w-3.5" />
            Create List
          </button>
        </form>

        <div className="flex-1 space-y-1 overflow-y-auto p-2">
          {lists.length === 0 ? (
            <div className="p-3 text-xs text-zinc-500">
              No virtual lists yet. Create a list, add URLs, domains, exceptions, or combine other lists, then pick it in a Pipeline <span className="font-mono text-zinc-300">Domain List Match</span> node.
            </div>
          ) : (
            lists.map((list) => {
              const active = list.id === selectedId;
              return (
                <button
                  key={list.id}
                  type="button"
                  onClick={() => setSelectedId(list.id)}
                  className={`w-full rounded border p-2.5 text-left transition ${
                    active
                      ? 'border-[var(--accent)] bg-[#252526]'
                      : 'border-[#2b2b2b] bg-[#1e1e1e] hover:border-[#3c3c3c]'
                  }`}
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="truncate text-xs font-semibold text-white">
                      {list.name}
                    </span>
                    <span
                      className={`shrink-0 rounded px-1.5 py-0.5 text-[10px] ${
                        list.enabled
                          ? 'bg-emerald-500/15 text-emerald-300'
                          : 'bg-zinc-700/40 text-zinc-400'
                      }`}
                    >
                      {list.enabled ? 'enabled' : 'disabled'}
                    </span>
                  </div>
                  <div className="mt-1 flex items-center justify-between text-[11px] text-zinc-400">
                    <span>
                      {list.compiledDomainCount.toLocaleString()} rules · {list.urls.length} URL
                    </span>
                    {list.referencedListIds.length > 0 && (
                      <span className="inline-flex items-center gap-0.5 text-zinc-400">
                        <Link2 className="h-3 w-3" />
                        {list.referencedListIds.length}
                      </span>
                    )}
                  </div>
                  {list.lastError && (
                    <div className="mt-1 flex items-center gap-1 truncate text-[10px] text-amber-300">
                      <AlertCircle className="h-3 w-3 shrink-0" />
                      {list.lastError}
                    </div>
                  )}
                </button>
              );
            })
          )}
        </div>
      </aside>

      {/* Main editor */}
      <div className="flex-1 overflow-y-auto p-6">
        {status && (
          <div
            className={`mb-4 rounded border px-3 py-2 text-xs ${
              status.ok
                ? 'border-emerald-700/60 bg-emerald-950/30 text-emerald-200'
                : 'border-red-700/60 bg-red-950/40 text-red-200'
            }`}
          >
            {status.text}
          </div>
        )}

        {!selectedList ? (
          <div className="rounded border border-[#2b2b2b] bg-[#181818] p-6 text-xs text-zinc-400">
            Select or create a virtual Domain List on the left. Each list compiles external URLs, custom rules, nested list references, and exceptions into a single zero-allocation <span className="font-mono text-zinc-200">FlatDomainTrie</span>.
          </div>
        ) : (
          <form onSubmit={handleSave} className="space-y-5">
            {/* Header + actions */}
            <section className="rounded border border-[#2b2b2b] bg-[#181818] p-4">
              <div className="flex flex-wrap items-start justify-between gap-3">
                <div className="grid min-w-0 flex-1 gap-3 sm:grid-cols-2">
                  <div>
                    <label className="block text-[11px] text-zinc-400">List Name</label>
                    <input
                      type="text"
                      value={name}
                      onChange={(e) => setName(e.target.value)}
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs font-semibold text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Description</label>
                    <input
                      type="text"
                      value={description}
                      onChange={(e) => setDescription(e.target.value)}
                      placeholder="Optional description..."
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-zinc-200 focus:border-zinc-500 focus:outline-none"
                    />
                  </div>
                </div>

                <div className="flex flex-wrap items-center gap-2 pt-4">
                  <button
                    type="button"
                    onClick={() => setEnabled((v) => !v)}
                    className={`rounded border px-2.5 py-1.5 text-xs font-medium ${
                      enabled
                        ? 'border-emerald-600/60 bg-emerald-950/30 text-emerald-300'
                        : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400'
                    }`}
                  >
                    {enabled ? 'Enabled' : 'Disabled'}
                  </button>
                  <button
                    type="button"
                    onClick={() => void handleRefreshOne()}
                    disabled={refreshingId === selectedList.id}
                    className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-zinc-200 hover:border-white disabled:opacity-50"
                  >
                    <RefreshCw
                      className={`h-3.5 w-3.5 ${
                        refreshingId === selectedList.id ? 'animate-spin' : ''
                      }`}
                    />
                    Refresh URLs
                  </button>
                  <button
                    type="submit"
                    disabled={saving}
                    className="inline-flex items-center gap-1.5 rounded bg-[var(--accent)] px-3 py-1.5 text-xs font-semibold text-[var(--accent-fg)] hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    <Save className="h-3.5 w-3.5" />
                    {saving ? 'Saving...' : 'Save & Rebuild'}
                  </button>
                  <button
                    type="button"
                    onClick={() => void handleDelete()}
                    className="inline-flex items-center gap-1 rounded border border-red-800/60 bg-red-950/30 px-2.5 py-1.5 text-xs text-red-300 hover:bg-red-900/40"
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                    Delete
                  </button>
                </div>
              </div>

              <div className="mt-3 flex flex-wrap items-center gap-4 border-t border-[#2b2b2b] pt-3 text-[11px] text-zinc-400">
                <span>
                  Compiled rules:{' '}
                  <span className="font-mono text-white">
                    {selectedList.compiledDomainCount.toLocaleString()}
                  </span>
                </span>
                <span>
                  Last refresh:{' '}
                  <span className="font-mono text-zinc-300">
                    {selectedList.lastRefreshedAtUtc
                      ? new Date(selectedList.lastRefreshedAtUtc).toLocaleString()
                      : 'never'}
                  </span>
                </span>
                {selectedList.lastError && (
                  <span className="text-amber-300">Error: {selectedList.lastError}</span>
                )}
              </div>

              {/* Behavior options */}
              <div className="mt-3 grid gap-3 border-t border-[#2b2b2b] pt-3 sm:grid-cols-3">
                <button
                  type="button"
                  onClick={() => setMatchSubdomains((v) => !v)}
                  className="flex items-center justify-between rounded border border-[#2b2b2b] bg-[#1e1e1e] px-3 py-2 text-left text-xs"
                >
                  <span className="text-zinc-200">Match Subdomains</span>
                  <span className={matchSubdomains ? 'text-[var(--accent)]' : 'text-zinc-500'}>
                    {matchSubdomains ? 'On' : 'Off'}
                  </span>
                </button>
                <button
                  type="button"
                  onClick={() => setAutoRefreshEnabled((v) => !v)}
                  className="flex items-center justify-between rounded border border-[#2b2b2b] bg-[#1e1e1e] px-3 py-2 text-left text-xs"
                >
                  <span className="text-zinc-200">Auto Refresh URLs</span>
                  <span className={autoRefreshEnabled ? 'text-[var(--accent)]' : 'text-zinc-500'}>
                    {autoRefreshEnabled ? 'On' : 'Off'}
                  </span>
                </button>
                <div className="flex items-center justify-between gap-2 rounded border border-[#2b2b2b] bg-[#1e1e1e] px-3 py-1.5 text-xs">
                  <span className="text-zinc-200">Interval (h)</span>
                  <input
                    type="number"
                    min={1}
                    max={24}
                    value={refreshIntervalHours}
                    onChange={(e) => setRefreshIntervalHours(Number(e.target.value))}
                    className="w-16 rounded border border-[#3c3c3c] bg-[#141414] px-2 py-0.5 text-right font-mono text-xs text-white"
                  />
                </div>
              </div>
            </section>

            {/* Referenced virtual lists */}
            <section className="rounded border border-[#2b2b2b] bg-[#181818] p-4">
              <div className="text-xs font-semibold text-white">
                Include Other Virtual Lists ({referencedListIds.length})
              </div>
              <div className="mt-0.5 text-[11px] text-zinc-400">
                Compose reusable blocklists/allowlists by referencing other virtual lists here (cycles are blocked automatically).
              </div>
              {otherLists.length === 0 ? (
                <div className="mt-2 text-xs text-zinc-500">
                  Create another list to reference it here.
                </div>
              ) : (
                <div className="mt-3 flex flex-wrap gap-2">
                  {otherLists.map((other) => {
                    const checked = referencedListIds.includes(other.id);
                    return (
                      <button
                        key={other.id}
                        type="button"
                        onClick={() => toggleReferencedList(other.id)}
                        className={`inline-flex items-center gap-1.5 rounded border px-2.5 py-1 text-xs transition ${
                          checked
                            ? 'border-[var(--accent)] bg-[var(--accent)]/15 text-white'
                            : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400 hover:border-zinc-500 hover:text-zinc-200'
                        }`}
                      >
                        <Link2 className="h-3 w-3" />
                        <span>{other.name}</span>
                        <span className="font-mono text-[10px] text-zinc-400">
                          ({other.compiledDomainCount.toLocaleString()})
                        </span>
                      </button>
                    );
                  })}
                </div>
              )}
            </section>

            {/* URLs + Domains + Exceptions */}
            <div className="grid gap-4 lg:grid-cols-3">
              <section className="flex flex-col rounded border border-[#2b2b2b] bg-[#181818] p-4">
                <label className="text-xs font-semibold text-white">
                  External List URLs
                </label>
                <span className="mt-0.5 text-[11px] text-zinc-400">
                  One HTTP(S) or file:// URL per line (hosts, plain domains, or AdGuard syntax).
                </span>
                <textarea
                  rows={10}
                  value={urlsText}
                  onChange={(e) => setUrlsText(e.target.value)}
                  placeholder={'https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/adblock/pro.mini.txt'}
                  className="mt-2 flex-1 rounded border border-[#3c3c3c] bg-[#141414] p-2.5 font-mono text-[11px] text-zinc-200 placeholder-zinc-600 focus:border-[var(--accent)] focus:outline-none"
                />
              </section>

              <section className="flex flex-col rounded border border-[#2b2b2b] bg-[#181818] p-4">
                <label className="text-xs font-semibold text-white">
                  Custom Domains &amp; Rules
                </label>
                <span className="mt-0.5 text-[11px] text-zinc-400">
                  One entry per line (`example.com`, `*.ads.com`, `||tracker.net^`, `@@||allow.net^`).
                </span>
                <textarea
                  rows={10}
                  value={domainsText}
                  onChange={(e) => setDomainsText(e.target.value)}
                  placeholder={'add.example.com\n*.telemetry.vendor.org'}
                  className="mt-2 flex-1 rounded border border-[#3c3c3c] bg-[#141414] p-2.5 font-mono text-[11px] text-zinc-200 placeholder-zinc-600 focus:border-[var(--accent)] focus:outline-none"
                />
              </section>

              <section className="flex flex-col rounded border border-[#2b2b2b] bg-[#181818] p-4">
                <label className="text-xs font-semibold text-white">
                  Exceptions (In-Tree Allow)
                </label>
                <span className="mt-0.5 text-[11px] text-zinc-400">
                  Subdomains/domains excluded from matching inside the same trie (e.g. `subadd.add.example.com`).
                </span>
                <textarea
                  rows={10}
                  value={excludeText}
                  onChange={(e) => setExcludeText(e.target.value)}
                  placeholder={'subadd.add.example.com\n*.safe.example.com'}
                  className="mt-2 flex-1 rounded border border-[#3c3c3c] bg-[#141414] p-2.5 font-mono text-[11px] text-emerald-200 placeholder-zinc-600 focus:border-[var(--accent)] focus:outline-none"
                />
              </section>
            </div>
          </form>
        )}

        {/* Domain matcher test bar */}
        {selectedList && (
          <section className="mt-5 rounded border border-[#2b2b2b] bg-[#181818] p-4">
            <form onSubmit={handleTestDomain} className="flex flex-wrap items-center gap-2">
              <Search className="h-4 w-4 text-zinc-400" />
              <input
                type="text"
                value={testDomainInput}
                onChange={(e) => setTestDomainInput(e.target.value)}
                placeholder="Test compiled trie against a domain (e.g. subadd.add.example.com)"
                className="min-w-64 flex-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
              />
              <button
                type="submit"
                className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-1.5 text-xs font-medium text-white hover:border-white"
              >
                Test Domain
              </button>
              {testResult && (
                <span
                  className={`inline-flex items-center gap-1 rounded px-2.5 py-1 font-mono text-xs ${
                    testResult.matched
                      ? 'bg-red-500/15 text-red-300'
                      : 'bg-emerald-500/15 text-emerald-300'
                  }`}
                >
                  <CheckCircle2 className="h-3.5 w-3.5" />
                  {testResult.domain}: {testResult.matched ? 'MATCHED' : 'NOT MATCHED'}
                </span>
              )}
            </form>
          </section>
        )}
      </div>
    </div>
  );
}
