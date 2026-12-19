import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  AlertCircle,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  Hash,
  Link2,
  ListFilter,
  Plus,
  RefreshCw,
  Save,
  Search,
  Trash2,
  X,
} from 'lucide-react';
import { api, type DomainListDto } from '../api/client';

interface DomainListsPageProps {
  onListsChanged?: () => Promise<void> | void;
}

interface ContentTag {
  id: string;
  label: string;
  lineIndex: number;
  lineNumber: number;
  charOffset: number;
  lineLength: number;
}

interface ContentSummary {
  urls: number;
  rules: number;
  excludes: number;
  includes: number;
  tags: ContentTag[];
}

function renderHighlightedLine(line: string, index: number) {
  const leadingMatch = /^\s*/.exec(line);
  const leading = leadingMatch ? leadingMatch[0] : '';
  const body = line.slice(leading.length);

  if (!body) {
    return <span key={index}>{'\n'}</span>;
  }

  if (body.startsWith('#') || body.startsWith('//') || body.startsWith(';')) {
    return (
      <span key={index} className={/^#\s*\[.+\]/.test(body) || /^#\s*@section/i.test(body) ? 'font-medium text-zinc-400' : 'text-zinc-500'}>
        {line}
        {'\n'}
      </span>
    );
  }

  const withoutBang = body.startsWith('!') ? body.slice(1).trimStart() : body;
  const isUrlCandidate =
    withoutBang.startsWith('https://') ||
    withoutBang.startsWith('http://') ||
    withoutBang.startsWith('file://');

  const commentIdx = isUrlCandidate ? body.indexOf(' #') : body.indexOf('#');
  const rulePart = commentIdx >= 0 ? body.slice(0, commentIdx) : body;
  const commentPart = commentIdx >= 0 ? body.slice(commentIdx) : '';

  let ruleClass = 'text-zinc-200';
  if (body.startsWith('!')) {
    ruleClass = 'text-rose-300';
  } else if (body.startsWith('@')) {
    ruleClass = 'text-amber-300';
  } else if (isUrlCandidate) {
    ruleClass = 'text-sky-300';
  }

  return (
    <span key={index}>
      {leading}
      <span className={ruleClass}>{rulePart}</span>
      {commentPart && <span className="text-zinc-500">{commentPart}</span>}
      {'\n'}
    </span>
  );
}

function analyzeUnifiedContent(raw: string): ContentSummary {
  const lines = raw.split(/\r?\n/);
  let urls = 0;
  let rules = 0;
  let excludes = 0;
  let includes = 0;
  const tags: ContentTag[] = [];
  let offset = 0;

  for (let i = 0; i < lines.length; i++) {
    const rawLine = lines[i];
    const trimmed = rawLine.trim();

    if (trimmed.length > 0) {
      if (trimmed.startsWith('#') || trimmed.startsWith('//')) {
        let label = trimmed.replace(/^#+\s*/, '').replace(/^\/\/+\s*/, '').trim();
        if (label.startsWith('[') && label.endsWith(']') && label.length > 2) {
          label = label.slice(1, -1).trim();
        }
        if (label.toLowerCase().startsWith('@tag:')) {
          label = label.slice(5).trim();
        }
        if (label.length > 0 && !/^[-=_*]{3,}$/.test(label)) {
          tags.push({
            id: `tag-${i}-${offset}`,
            label,
            lineIndex: i,
            lineNumber: i + 1,
            charOffset: offset,
            lineLength: rawLine.length,
          });
        }
      } else if (!trimmed.startsWith(';') && !trimmed.startsWith('[')) {
        const lower = trimmed.toLowerCase();
        if (
          lower.startsWith('http://') ||
          lower.startsWith('https://') ||
          lower.startsWith('file://')
        ) {
          urls++;
        } else if (trimmed.startsWith('@')) {
          includes++;
        } else if (trimmed.startsWith('!') || trimmed.startsWith('@@')) {
          excludes++;
        } else {
          rules++;
        }
      }
    }

    offset += rawLine.length + 1;
  }

  return { urls, rules, excludes, includes, tags };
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

  // Edit form (synced only when switching selectedId)
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [enabled, setEnabled] = useState(true);
  const [matchSubdomains, setMatchSubdomains] = useState(true);
  const [autoRefreshEnabled, setAutoRefreshEnabled] = useState(true);
  const [refreshIntervalHours, setRefreshIntervalHours] = useState(4);
  const [rawContent, setRawContent] = useState('');

  // Right-side section tag search & mobile panels
  const [tagSearch, setTagSearch] = useState('');
  const [activeTagId, setActiveTagId] = useState<string | null>(null);
  const [mobileListsOpen, setMobileListsOpen] = useState(false);
  const [mobileTagsOpen, setMobileTagsOpen] = useState(false);
  const editorRef = useRef<HTMLTextAreaElement | null>(null);
  const highlightRef = useRef<HTMLPreElement | null>(null);

  const syncHighlightScroll = () => {
    const el = editorRef.current;
    const hl = highlightRef.current;
    if (!el || !hl) return;
    hl.scrollTop = el.scrollTop;
    hl.scrollLeft = el.scrollLeft;
  };

  // Domain tester
  const [testDomainInput, setTestDomainInput] = useState('');
  const [testResult, setTestResult] = useState<{ domain: string; matched: boolean } | null>(null);

  const loadLists = useCallback(async (forceSelectId?: string | null) => {
    setLoading(true);
    try {
      const data = await api.getDomainLists();
      setLists(data);
      if (forceSelectId !== undefined) {
        setSelectedId(forceSelectId);
      } else {
        setSelectedId((prev) => (prev && data.some((l) => l.id === prev) ? prev : null));
      }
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
    void loadLists(null);
  }, [loadLists]);

  const selectedList = useMemo(
    () => lists.find((l) => l.id === selectedId) ?? null,
    [lists, selectedId],
  );

  const syncFormFromList = useCallback((list: DomainListDto) => {
    setName(list.name);
    setDescription(list.description);
    setEnabled(list.enabled);
    setMatchSubdomains(list.matchSubdomains);
    setAutoRefreshEnabled(list.autoRefreshEnabled);
    setRefreshIntervalHours(list.refreshIntervalHours);
    setRawContent(list.rawContent ?? '');
    setTestResult(null);
    setActiveTagId(null);
  }, []);

  useEffect(() => {
    if (selectedList) {
      syncFormFromList(selectedList);
    }
  }, [selectedList?.id, syncFormFromList, selectedList]);

  const summary = useMemo(() => analyzeUnifiedContent(rawContent), [rawContent]);

  const filteredTags = useMemo(() => {
    const q = tagSearch.trim().toLowerCase();
    if (!q) return summary.tags;
    return summary.tags.filter((t) => t.label.toLowerCase().includes(q));
  }, [summary.tags, tagSearch]);

  const otherLists = useMemo(
    () => lists.filter((l) => l.id !== selectedId),
    [lists, selectedId],
  );

  const handleSelectList = (id: string) => {
    setStatus(null);
    setSelectedId((prev) => (prev === id ? null : id));
  };

  const handleCreate = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!newName.trim() || saving) return;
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
        rawContent: '# [Rules]\n',
      });
      setNewName('');
      setNewDescription('');
      await loadLists(created.id);
      syncFormFromList(created);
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
    if (!selectedList || !name.trim() || saving) return;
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
        rawContent,
      });
      await loadLists(updated.id);
      syncFormFromList(updated);
      await onListsChanged?.();
      setStatus({
        ok: true,
        text: `Saved '${updated.name}' (${updated.compiledDomainCount.toLocaleString()} rules compiled).`,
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
      const deletedName = selectedList.name;
      await api.deleteDomainList(selectedList.id);
      await loadLists(null);
      await onListsChanged?.();
      setStatus({ ok: true, text: `Deleted list '${deletedName}'.` });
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
      await loadLists(selectedList.id);
      syncFormFromList(refreshed);
      await onListsChanged?.();
      setStatus({
        ok: !refreshed.lastError,
        text: refreshed.lastError
          ? `Refreshed with errors: ${refreshed.lastError}`
          : `Refreshed '${refreshed.name}': ${refreshed.compiledDomainCount.toLocaleString()} rules compiled.`,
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

  const insertLineSnippet = (snippet: string) => {
    const el = editorRef.current;
    if (!el) {
      setRawContent((prev) => (prev && !prev.endsWith('\n') ? `${prev}\n${snippet}` : `${prev}${snippet}`));
      return;
    }

    const start = el.selectionStart ?? rawContent.length;
    const prefix = start > 0 && rawContent[start - 1] !== '\n' ? '\n' : '';
    const suffix = start < rawContent.length && rawContent[start] !== '\n' ? '\n' : '';
    const next = `${rawContent.slice(0, start)}${prefix}${snippet}${suffix}${rawContent.slice(start)}`;
    setRawContent(next);
    window.requestAnimationFrame(() => {
      el.focus();
      const pos = start + prefix.length + snippet.length;
      el.setSelectionRange(pos, pos);
    });
  };

  const jumpToTag = (tag: ContentTag) => {
    setActiveTagId(tag.id);
    setMobileTagsOpen(false);
    const el = editorRef.current;
    if (!el) return;
    el.focus();
    el.setSelectionRange(tag.charOffset, tag.charOffset + tag.lineLength);

    const lineHeight = 18;
    const targetTop = Math.max(0, tag.lineIndex * lineHeight - el.clientHeight * 0.25);
    el.scrollTo({ top: targetTop, behavior: 'smooth' });
  };

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-hidden bg-[#1e1e1e] md:flex-row">
      {/* Mobile collapsible header for lists & tags */}
      <div className="flex shrink-0 items-center justify-between gap-2 border-b border-[#2b2b2b] bg-[#181818] px-3 py-2 md:hidden">
        <button
          type="button"
          onClick={() => setMobileListsOpen((v) => !v)}
          className="flex min-w-0 items-center gap-1.5 text-xs font-semibold text-white"
        >
          {mobileListsOpen ? <ChevronDown className="h-3.5 w-3.5 shrink-0" /> : <ChevronRight className="h-3.5 w-3.5 shrink-0" />}
          <ListFilter className="h-3.5 w-3.5 shrink-0 text-[var(--accent)]" />
          <span className="truncate">{selectedList ? selectedList.name : `Virtual Lists (${lists.length})`}</span>
        </button>
        {selectedList && (
          <button
            type="button"
            onClick={() => setMobileTagsOpen((v) => !v)}
            className="inline-flex shrink-0 items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-[11px] text-zinc-300"
          >
            <Hash className="h-3 w-3" />
            Tags ({filteredTags.length})
          </button>
        )}
      </div>

      {/* Left sidebar: Domain Lists */}
      <aside className={`${mobileListsOpen ? 'flex max-h-80 border-b' : 'hidden'} w-full shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] md:flex md:max-h-none md:w-72 md:border-b-0`}>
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
              className="btn-secondary px-2 py-1 text-[11px]"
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
            placeholder="New list name (e.g. Ads & Trackers)"
            className="w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
          />
          <input
            type="text"
            value={newDescription}
            onChange={(e) => setNewDescription(e.target.value)}
            placeholder="Description (optional)"
            className="ui-input"
          />
          <button
            type="submit"
            disabled={!newName.trim() || saving}
            className="flex w-full items-center justify-center gap-1.5 rounded bg-[var(--accent)] px-3 py-1.5 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-40"
          >
            <Plus className="h-3.5 w-3.5" />
            Create New List
          </button>
        </form>

        <div className="flex-1 space-y-1 overflow-y-auto p-2">
          {lists.length === 0 ? (
            <div className="p-3 text-xs text-zinc-500">
              No virtual lists yet. Create one above, then combine URLs, domains, <span className="font-mono text-zinc-300">@OtherList</span>, and <span className="font-mono text-zinc-300">!exceptions</span> in one editor.
            </div>
          ) : (
            lists.map((list) => {
              const active = list.id === selectedId;
              return (
                <button
                  key={list.id}
                  type="button"
                  onClick={() => {
                    handleSelectList(list.id);
                    setMobileListsOpen(false);
                  }}
                  className={`w-full rounded border p-2.5 text-left transition ${
                    active
                      ? 'border-[var(--accent)] bg-[#252526]'
                      : 'border-[#2b2b2b] bg-[#1e1e1e] hover:border-[#3c3c3c]'
                  } ${!list.enabled ? 'opacity-50' : ''}`}
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="truncate text-xs font-semibold text-white">
                      {list.name}
                    </span>
                    <span
                      className={`h-2 w-2 shrink-0 rounded-full ${
                        list.enabled ? 'bg-emerald-400' : 'bg-zinc-600'
                      }`}
                    />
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

      {/* Main unified editor */}
      <div className="flex min-w-0 flex-1 flex-col overflow-hidden">
        {status && (
          <div
            className={`mx-6 mt-4 rounded border px-3 py-2 text-xs ${
              status.ok
                ? 'border-emerald-700/60 bg-emerald-950/30 text-emerald-200'
                : 'border-red-700/60 bg-red-950/40 text-red-200'
            }`}
          >
            {status.text}
          </div>
        )}

        {!selectedList ? (
          <div className="p-6">
            <div className="rounded border border-[#2b2b2b] bg-[#181818] p-6 text-xs text-zinc-400">
              <div className="text-sm font-semibold text-white">Virtual Domain Lists</div>
              <p className="mt-2">
                Select a list on the left or create a new one. Every list uses a single unified editor:
              </p>
              <pre className="mt-3 rounded border border-[#2b2b2b] bg-[#141414] p-3 font-mono text-[11px] text-zinc-300">
{`# [External Lists]
https://raw.githubusercontent.com/hagezi/dns-blocklists/main/adblock/pro.mini.txt

# [Custom Domains]
*.doubleclick.net
youtube.com # video traffic

# [Include Lists & Exceptions]
@Base Ads
!studio.youtube.com`}
              </pre>
            </div>
          </div>
        ) : (
          <form onSubmit={handleSave} className="flex min-h-0 flex-1 flex-col space-y-4 overflow-y-auto p-6">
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
                      className="ui-input mt-1 text-zinc-200"
                    />
                  </div>
                </div>

                <div className="flex flex-wrap items-center gap-2 pt-4">
                  <label className="inline-flex cursor-pointer items-center gap-2 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-zinc-200">
                    <input
                      type="checkbox"
                      checked={enabled}
                      onChange={(e) => setEnabled(e.target.checked)}
                      className="h-3.5 w-3.5 accent-[var(--accent)]"
                    />
                    <span>Active</span>
                  </label>
                  <button
                    type="button"
                    onClick={() => void handleRefreshOne()}
                    disabled={refreshingId === selectedList.id}
                    className="btn-secondary"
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
                  <button
                    type="button"
                    onClick={() => setSelectedId(null)}
                    title="Close editor"
                    aria-label="Close editor"
                    className="btn-icon border border-[#3c3c3c] bg-[#1e1e1e]"
                  >
                    <X className="h-3.5 w-3.5" />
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
                <button
                  type="button"
                  onClick={() => setMatchSubdomains((v) => !v)}
                  className="rounded border border-[#2b2b2b] bg-[#1e1e1e] px-2 py-0.5 text-[11px]"
                >
                  Subdomains:{' '}
                  <span className={matchSubdomains ? 'text-[var(--accent)]' : 'text-zinc-500'}>
                    {matchSubdomains ? 'On' : 'Off'}
                  </span>
                </button>
                <button
                  type="button"
                  onClick={() => setAutoRefreshEnabled((v) => !v)}
                  className="rounded border border-[#2b2b2b] bg-[#1e1e1e] px-2 py-0.5 text-[11px]"
                >
                  Auto-sync:{' '}
                  <span className={autoRefreshEnabled ? 'text-[var(--accent)]' : 'text-zinc-500'}>
                    {autoRefreshEnabled ? `${refreshIntervalHours}h` : 'Off'}
                  </span>
                </button>
                {autoRefreshEnabled && (
                  <input
                    type="number"
                    min={1}
                    max={24}
                    value={refreshIntervalHours}
                    onChange={(e) => setRefreshIntervalHours(Number(e.target.value))}
                    className="w-12 rounded border border-[#3c3c3c] bg-[#141414] px-1.5 py-0.5 text-right font-mono text-[11px] text-white"
                    title="Refresh interval in hours"
                  />
                )}
              </div>
            </section>

            {/* Big Unified Textarea */}
            <section className="flex min-h-[380px] flex-1 flex-col rounded border border-[#2b2b2b] bg-[#181818] p-4">
              <div className="flex flex-wrap items-center justify-between gap-2 pb-2">
                <div className="flex flex-wrap items-center gap-2">
                  <span className="text-xs font-semibold text-white">Unified Rules Editor</span>
                  <span className="font-mono text-[11px] tabular-nums text-zinc-400">
                    {summary.urls} URL · {summary.rules} rules · {summary.excludes} !exc ·{' '}
                    {summary.includes} @lists · {summary.tags.length} #tags
                  </span>
                </div>
                <div className="flex flex-wrap items-center gap-1.5">
                  <button
                    type="button"
                    onClick={() => insertLineSnippet('# [Section Name]')}
                    className="btn-secondary px-2 py-0.5 font-mono text-[11px]"
                  >
                    + # Tag
                  </button>
                  <button
                    type="button"
                    onClick={() => insertLineSnippet('https://')}
                    className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-0.5 font-mono text-[11px] text-sky-300 hover:border-sky-400"
                  >
                    + URL
                  </button>
                  <button
                    type="button"
                    onClick={() => insertLineSnippet('!allowed.example.com')}
                    className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-0.5 font-mono text-[11px] text-rose-300 hover:border-rose-400"
                  >
                    + !Exception
                  </button>
                  {otherLists.slice(0, 5).map((other) => (
                    <button
                      key={other.id}
                      type="button"
                      onClick={() => insertLineSnippet(`@${other.name}`)}
                      className="inline-flex items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-0.5 font-mono text-[11px] text-amber-300 hover:border-amber-400"
                      title={`Insert @${other.name}`}
                    >
                      @{other.name}
                    </button>
                  ))}
                </div>
              </div>

              <div className="text-[11px] text-zinc-500">
                Syntax: <span className="font-mono text-zinc-400"># [Tag]</span> section comment ·{' '}
                <span className="font-mono text-sky-300">https://...</span> external list ·{' '}
                <span className="font-mono text-amber-300">@ListName</span> include list ·{' '}
                <span className="font-mono text-rose-300">!domain / !@list / !https://</span> exception ·{' '}
                <span className="font-mono text-zinc-200">domain / *.sub / ||rule^</span> direct rule
              </div>

              <div className="relative mt-2 min-h-[300px] flex-1 overflow-hidden rounded border border-[#3c3c3c] bg-[#141414] focus-within:border-[var(--accent)]">
                <pre
                  ref={highlightRef}
                  aria-hidden="true"
                  className="pointer-events-none absolute inset-0 m-0 overflow-hidden whitespace-pre-wrap break-words p-3 font-mono text-xs leading-[18px]"
                >
                  {rawContent ? rawContent.split(/\r?\n/).map(renderHighlightedLine) : null}
                </pre>
                <textarea
                  ref={editorRef}
                  value={rawContent}
                  onChange={(e) => setRawContent(e.target.value)}
                  onScroll={syncHighlightScroll}
                  spellCheck={false}
                  placeholder={`# [Blocklists]\nhttps://example.com/list.txt\n\n# [Custom Domains]\n*.ads.example.com\n\n# [Exceptions]\n!allowed.ads.example.com`}
                  className="relative z-10 h-full min-h-[300px] w-full resize-none overflow-auto whitespace-pre-wrap break-words bg-transparent p-3 font-mono text-xs leading-[18px] text-transparent caret-white placeholder-zinc-600 selection:bg-sky-500/30 focus:outline-none"
                />
              </div>
            </section>

            {/* Domain matcher test bar */}
            <section className="rounded border border-[#2b2b2b] bg-[#181818] p-3">
              <div className="flex flex-wrap items-center gap-2">
                <Search className="h-4 w-4 text-zinc-400" />
                <input
                  type="text"
                  value={testDomainInput}
                  onChange={(e) => setTestDomainInput(e.target.value)}
                  onKeyDown={(e) => {
                    if (e.key === 'Enter') {
                      e.preventDefault();
                      void handleTestDomain(e);
                    }
                  }}
                  placeholder="Test compiled trie against a domain (e.g. sub.example.com)"
                  className="min-w-64 flex-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
                />
                <button
                  type="button"
                  onClick={(e) => void handleTestDomain(e)}
                  className="btn-secondary font-medium text-white"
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
              </div>
            </section>
          </form>
        )}
      </div>

      {/* Right section/tag jump navigation (like Settings) */}
      {selectedList && (
        <aside className={`${mobileTagsOpen ? 'flex max-h-60 border-t' : 'hidden'} w-full shrink-0 flex-col border-l border-[#2a2a2a] bg-[#181818] p-4 lg:flex lg:max-h-none lg:w-64 lg:border-t-0`}>
          <div className="flex items-center gap-2 rounded border border-[#363636] bg-[#1e1e1e] px-2.5 py-1.5 focus-within:border-[var(--accent)]">
            <Search className="h-3.5 w-3.5 shrink-0 text-zinc-400" />
            <input
              type="text"
              value={tagSearch}
              onChange={(e) => setTagSearch(e.target.value)}
              placeholder="Jump to # tag..."
              className="w-full bg-transparent text-xs text-white placeholder-zinc-500 focus:outline-none"
            />
          </div>

          <div className="mt-4 flex-1 overflow-y-auto">
            <div className="flex items-center gap-1.5 px-2 text-[11px] font-medium text-zinc-500">
              <Hash className="h-3 w-3" />
              <span>Sections / Tags ({filteredTags.length})</span>
            </div>

            {filteredTags.length === 0 ? (
              <div className="mt-2 px-2 text-[11px] text-zinc-500">
                Add <span className="font-mono text-zinc-300"># [Section]</span> or{' '}
                <span className="font-mono text-zinc-300"># comment</span> lines to jump directly to parts of this list.
              </div>
            ) : (
              <div className="mt-2 space-y-0.5">
                {filteredTags.map((tag) => {
                  const active = activeTagId === tag.id;
                  return (
                    <button
                      key={tag.id}
                      type="button"
                      onClick={() => jumpToTag(tag)}
                      className={`flex w-full items-center justify-between gap-2 border-l-2 px-2.5 py-1.5 text-left text-xs transition ${
                        active
                          ? 'border-[var(--accent)] text-white'
                          : 'border-transparent text-zinc-400 hover:border-zinc-600 hover:text-zinc-200'
                      }`}
                    >
                      <span className="truncate">{tag.label}</span>
                      <span className="shrink-0 font-mono text-[10px] tabular-nums text-zinc-500">
                        L{tag.lineNumber}
                      </span>
                    </button>
                  );
                })}
              </div>
            )}
          </div>
        </aside>
      )}
    </div>
  );
}
