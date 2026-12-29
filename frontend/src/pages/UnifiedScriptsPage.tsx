import { useCallback, useEffect, useMemo, useState } from 'react';
import Editor, { type BeforeMount } from '@monaco-editor/react';
import {
  AlertCircle,
  CheckCircle2,
  Code2,
  Download,
  FileCode2,
  Play,
  Plus,
  RefreshCw,
  Save,
  Search,
  Sparkles,
} from 'lucide-react';
import {
  api,
  type ProxyJsAssetDto,
  type RotoScriptDto,
  type ScriptSourceSummary,
} from '../api/client';
import { TwoStepDeleteButton } from '../components/TwoStepDeleteButton';

type ScriptKind = 'csharp' | 'js' | 'roto';

interface UnifiedScriptItem {
  key: string;
  id: string;
  kind: ScriptKind;
  title: string;
  subtitle: string;
  enabled: boolean;
  hasError: boolean;
  errorText?: string | null;
}

const DEFAULT_CS_TEMPLATE = `public class CustomDnsScript : DnsScript
{
    public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
    {
        if (Next is not null)
        {
            await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
        }
    }
}`;

const DEFAULT_JS_TEMPLATE = `(() => {
  console.log('[mendako] injected on', location.href);
})();
`;

const DEFAULT_ROTO_TEMPLATE = `fn allow(url: String) -> bool {
    true
}

fn rewrite(url: String) -> String {
    ""
}
`;

const ROTO_TEMPLATES: { id: string; label: string; description: string; code: string }[] = [
  {
    id: 'rate-cap',
    label: 'Rate Cap (state)',
    description: 'Block requests after N hits using atomic counter_inc()',
    code: `fn allow(url: String) -> bool {\n    let hits = counter_inc(url);\n    if hits > 100 {\n        let _ = log_info("rate cap hit");\n        return false;\n    }\n    true\n}\n`,
  },
  {
    id: 'kv-flag',
    label: 'KV Maintenance Flag',
    description: 'Read/write shared in-memory state with kv_get / kv_set',
    code: `fn allow(url: String) -> bool {\n    let mode = kv_get("maintenance");\n    if mode == "on" {\n        return false;\n    }\n    let _ = kv_set("last_url", url);\n    true\n}\n`,
  },
  {
    id: 'canary',
    label: 'Canary Redirect',
    description: 'Send every 5th request to canary host via counter_inc()',
    code: `fn allow(url: String) -> bool {\n    true\n}\n\nfn rewrite(url: String) -> String {\n    let n = counter_inc("canary_hits");\n    if n % 5 == 0 {\n        return "https://canary.example.com/";\n    }\n    ""\n}\n`,
  },
  {
    id: 'admin-guard',
    label: 'Admin Guard + Log',
    description: 'Log and block /admin paths',
    code: `fn allow(url: String) -> bool {\n    if url.contains("/admin") {\n        let _ = log_info(url);\n        return false;\n    }\n    true\n}\n`,
  },
];

const KIND_META: Record<ScriptKind, { badge: string; label: string; badgeClass: string; monacoLang: string }> = {
  csharp: {
    badge: 'CS',
    label: 'C# DNS',
    badgeClass: 'border-sky-500/40 bg-sky-950/50 text-sky-300',
    monacoLang: 'csharp',
  },
  js: {
    badge: 'JS',
    label: 'Proxy JS',
    badgeClass: 'border-amber-500/40 bg-amber-950/50 text-amber-300',
    monacoLang: 'javascript',
  },
  roto: {
    badge: 'ROTO',
    label: 'Edge Roto',
    badgeClass: 'border-purple-500/40 bg-purple-950/50 text-purple-300',
    monacoLang: 'roto',
  },
};

const registerRotoLanguage: BeforeMount = (monaco) => {
  if (monaco.languages.getLanguages().some((lang: { id: string }) => lang.id === 'roto')) {
    return;
  }
  monaco.languages.register({ id: 'roto' });
  monaco.languages.setMonarchTokensProvider('roto', {
    keywords: ['fn', 'let', 'if', 'else', 'return', 'true', 'false', 'match', 'type', 'record', 'enum'],
    types: ['bool', 'String', 'i32', 'i64', 'u32', 'u64', 'f32', 'f64', 'IpAddr'],
    tokenizer: {
      root: [
        [/\/\/.*$/, 'comment'],
        [/"([^"\\]|\\.)*"/, 'string'],
        [/\b\d+(\.\d+)?\b/, 'number'],
        [/[a-zA-Z_][\w]*/, {
          cases: {
            '@keywords': 'keyword',
            '@types': 'type',
            '@default': 'identifier',
          },
        }],
      ],
    },
  });
};

interface UnifiedScriptsPageProps {
  onCompiled?: () => Promise<void>;
}

export function UnifiedScriptsPage({ onCompiled }: UnifiedScriptsPageProps) {
  const [csSources, setCsSources] = useState<ScriptSourceSummary[]>([]);
  const [jsAssets, setJsAssets] = useState<ProxyJsAssetDto[]>([]);
  const [rotoScripts, setRotoScripts] = useState<RotoScriptDto[]>([]);

  const [filterKind, setFilterKind] = useState<'all' | ScriptKind>('all');
  const [search, setSearch] = useState('');
  const [selectedKey, setSelectedKey] = useState<string | null>(null);

  const [loading, setLoading] = useState(true);
  const [fileLoading, setFileLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);

  // Active file editor state
  const [code, setCode] = useState('');
  const [dirty, setDirty] = useState(false);

  // Kind-specific editable metadata
  const [csName, setCsName] = useState('');
  const [csDescription, setCsDescription] = useState('');
  const [csEnabled, setCsEnabled] = useState(true);

  const [jsSlug, setJsSlug] = useState('');
  const [jsName, setJsName] = useState('');
  const [jsEnabled, setJsEnabled] = useState(true);
  const [jsContentType, setJsContentType] = useState('application/javascript; charset=utf-8');
  const [jsCacheControl, setJsCacheControl] = useState('public, max-age=300');
  const [jsInline, setJsInline] = useState(false);

  const [importOpen, setImportOpen] = useState(false);
  const [importUrl, setImportUrl] = useState('');
  const [importSha256, setImportSha256] = useState('');
  const [importing, setImporting] = useState(false);

  const [rotoName, setRotoName] = useState('');
  const [rotoEnabled, setRotoEnabled] = useState(true);
  const [rotoPriority, setRotoPriority] = useState(100);
  const [rotoHostPattern, setRotoHostPattern] = useState('.*');
  const [rotoPathPattern, setRotoPathPattern] = useState('');

  const loadList = useCallback(async () => {
    setLoading(true);
    try {
      const [cs, js, roto] = await Promise.all([
        api.getScriptSources().catch(() => [] as ScriptSourceSummary[]),
        api.getJsAssets().catch(() => [] as ProxyJsAssetDto[]),
        api.getRotoScripts().catch(() => [] as RotoScriptDto[]),
      ]);
      setCsSources(cs);
      setJsAssets(js);
      setRotoScripts(roto);
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void loadList();
  }, [loadList]);

  const allItems = useMemo<UnifiedScriptItem[]>(() => {
    const list: UnifiedScriptItem[] = [
      ...csSources.map((s) => ({
        key: `csharp:${s.id}`,
        id: s.id,
        kind: 'csharp' as const,
        title: s.scriptName,
        subtitle: s.description || (s.hasDraftChanges ? 'Draft modified' : 'DNS Pipeline C#'),
        enabled: s.enabled,
        hasError: Boolean(s.lastCompileError),
        errorText: s.lastCompileError,
      })),
      ...jsAssets.map((a) => ({
        key: `js:${a.id}`,
        id: a.id,
        kind: 'js' as const,
        title: a.name || a.slug,
        subtitle: `/__mendako/js/${a.slug}.js`,
        enabled: a.enabled,
        hasError: false,
      })),
      ...rotoScripts.map((r) => ({
        key: `roto:${r.id}`,
        id: r.id,
        kind: 'roto' as const,
        title: r.name,
        subtitle: `${r.hostPattern}${r.pathPattern ? ` ${r.pathPattern}` : ''}`,
        enabled: r.enabled,
        hasError: Boolean(r.lastCompileError),
        errorText: r.lastCompileError,
      })),
    ];
    return list;
  }, [csSources, jsAssets, rotoScripts]);

  const filteredItems = useMemo(() => {
    const q = search.trim().toLowerCase();
    return allItems.filter((item) => {
      if (filterKind !== 'all' && item.kind !== filterKind) return false;
      if (!q) return true;
      return (
        item.title.toLowerCase().includes(q)
        || item.subtitle.toLowerCase().includes(q)
        || item.kind.includes(q)
      );
    });
  }, [allItems, filterKind, search]);

  const selectedItem = useMemo(
    () => allItems.find((i) => i.key === selectedKey) ?? null,
    [allItems, selectedKey],
  );

  // Auto-select first item once loaded
  useEffect(() => {
    if (!selectedKey && allItems.length > 0) {
      setSelectedKey(allItems[0].key);
    }
  }, [allItems, selectedKey]);

  // Load selected file content into editor
  useEffect(() => {
    if (!selectedItem) return;
    let cancelled = false;
    setMessage(null);
    setDirty(false);

    if (selectedItem.kind === 'csharp') {
      setFileLoading(true);
      api
        .getScriptSource(selectedItem.id)
        .then((details) => {
          if (cancelled) return;
          setCsName(details.scriptName);
          setCsDescription(details.description ?? '');
          setCsEnabled(details.enabled);
          setCode(details.draftCode ?? '');
        })
        .catch((err) => {
          if (!cancelled) {
            setMessage({ ok: false, text: err instanceof Error ? err.message : 'Failed to load C# script.' });
          }
        })
        .finally(() => {
          if (!cancelled) setFileLoading(false);
        });
    } else if (selectedItem.kind === 'js') {
      const asset = jsAssets.find((a) => a.id === selectedItem.id);
      if (asset) {
        setJsSlug(asset.slug);
        setJsName(asset.name);
        setJsEnabled(asset.enabled);
        setJsContentType(asset.contentType || 'application/javascript; charset=utf-8');
        setJsCacheControl(asset.cacheControl || 'public, max-age=300');
        setJsInline(Boolean(asset.inline));
        setCode(asset.content ?? '');
      }
    } else {
      const script = rotoScripts.find((r) => r.id === selectedItem.id);
      if (script) {
        setRotoName(script.name);
        setRotoEnabled(script.enabled);
        setRotoPriority(script.priority);
        setRotoHostPattern(script.hostPattern);
        setRotoPathPattern(script.pathPattern ?? '');
        setCode(script.source ?? '');
      }
    }

    return () => {
      cancelled = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [selectedItem?.key]);

  const handleSave = useCallback(async () => {
    if (!selectedItem || saving) return;
    setSaving(true);
    setMessage(null);
    try {
      if (selectedItem.kind === 'csharp') {
        await api.updateScriptDraft(selectedItem.id, {
          scriptName: csName.trim() || selectedItem.title,
          description: csDescription,
          draftCode: code,
          enabled: csEnabled,
        });
        setMessage({ ok: true, text: 'C# draft saved.' });
      } else if (selectedItem.kind === 'js') {
        await api.updateJsAsset(selectedItem.id, {
          slug: jsSlug.trim(),
          name: jsName.trim() || jsSlug.trim(),
          enabled: jsEnabled,
          content: code,
          contentType: jsContentType.trim() || 'application/javascript; charset=utf-8',
          cacheControl: jsCacheControl.trim() || 'public, max-age=300',
          inline: jsInline,
        });
        setMessage({ ok: true, text: 'JS asset saved and reloaded.' });
      } else {
        await api.updateRotoScript(selectedItem.id, {
          name: rotoName.trim() || selectedItem.title,
          enabled: rotoEnabled,
          priority: Number(rotoPriority) || 100,
          hostPattern: rotoHostPattern.trim() || '.*',
          pathPattern: rotoPathPattern.trim() || null,
          source: code,
        });
        setMessage({ ok: true, text: 'Roto script saved and reloaded.' });
      }
      setDirty(false);
      await loadList();
    } catch (err) {
      setMessage({ ok: false, text: err instanceof Error ? err.message : 'Save failed.' });
    } finally {
      setSaving(false);
    }
  }, [
    selectedItem,
    saving,
    csName,
    csDescription,
    csEnabled,
    jsSlug,
    jsName,
    jsEnabled,
    jsContentType,
    jsCacheControl,
    rotoName,
    rotoEnabled,
    rotoPriority,
    rotoHostPattern,
    rotoPathPattern,
    code,
    loadList,
  ]);

  const handlePublishCs = useCallback(async () => {
    if (!selectedItem || selectedItem.kind !== 'csharp' || saving) return;
    setSaving(true);
    setMessage(null);
    try {
      const res = await api.publishScript(selectedItem.id, { code });
      if (res.success) {
        setDirty(false);
        setMessage({ ok: true, text: `Compiled & published v${res.version?.versionNumber ?? '?'}.` });
        await loadList();
        await onCompiled?.();
      } else {
        setMessage({ ok: false, text: res.error ?? 'Compile failed.' });
      }
    } catch (err) {
      setMessage({ ok: false, text: err instanceof Error ? err.message : 'Publish failed.' });
    } finally {
      setSaving(false);
    }
  }, [selectedItem, saving, code, loadList, onCompiled]);

  const handleCreate = async (kind: ScriptKind) => {
    setMessage(null);
    const stamp = Date.now().toString().slice(-4);
    try {
      if (kind === 'csharp') {
        const created = await api.createScriptSource({
          scriptName: `Script_${stamp}`,
          description: 'Custom DNS script',
          sourceCode: DEFAULT_CS_TEMPLATE,
        });
        await loadList();
        setSelectedKey(`csharp:${created.id}`);
      } else if (kind === 'js') {
        const slug = `script-${stamp}`;
        const created = await api.createJsAsset({
          slug,
          name: `JS Asset ${stamp}`,
          enabled: true,
          content: DEFAULT_JS_TEMPLATE,
          contentType: 'application/javascript; charset=utf-8',
          cacheControl: 'public, max-age=300',
        });
        await loadList();
        setSelectedKey(`js:${created.id}`);
      } else {
        const created = await api.createRotoScript({
          name: `edge-rule-${stamp}`,
          enabled: true,
          priority: 100,
          hostPattern: '.*\\.example\\.com$',
          pathPattern: null,
          source: DEFAULT_ROTO_TEMPLATE,
        });
        await loadList();
        setSelectedKey(`roto:${created.id}`);
      }
    } catch (err) {
      setMessage({ ok: false, text: err instanceof Error ? err.message : 'Create failed.' });
    }
  };

  const handleDelete = async () => {
    if (!selectedItem) return;
    setMessage(null);
    try {
      if (selectedItem.kind === 'csharp') {
        await api.deleteScriptSource(selectedItem.id);
      } else if (selectedItem.kind === 'js') {
        await api.deleteJsAsset(selectedItem.id);
      } else {
        await api.deleteRotoScript(selectedItem.id);
      }
      setSelectedKey(null);
      setCode('');
      setDirty(false);
      await loadList();
    } catch (err) {
      setMessage({ ok: false, text: err instanceof Error ? err.message : 'Delete failed.' });
    }
  };

  // Ctrl+S / Cmd+S shortcut
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
        e.preventDefault();
        void handleSave();
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [handleSave]);

  const counts = useMemo(
    () => ({
      all: allItems.length,
      csharp: csSources.length,
      js: jsAssets.length,
      roto: rotoScripts.length,
    }),
    [allItems.length, csSources.length, jsAssets.length, rotoScripts.length],
  );

  return (
    <div className="flex h-[calc(100vh-3.5rem)] min-h-[540px] w-full overflow-hidden bg-[#141414] text-zinc-200">
      {/* Left unified file explorer */}
      <aside className="flex w-72 shrink-0 flex-col border-r border-[#2a2a2a] bg-[#181818]">
        <div className="border-b border-[#262626] p-3 space-y-2.5">
          <div className="flex items-center justify-between">
            <div className="flex items-center gap-2 text-xs font-semibold text-white">
              <FileCode2 className="h-4 w-4 text-[var(--accent)]" />
              <span>All Scripts ({counts.all})</span>
            </div>
            <button
              type="button"
              onClick={() => void loadList()}
              title="Refresh list"
              className="rounded p-1 text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
            >
              <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} />
            </button>
          </div>

          <div className="flex items-center gap-2 rounded border border-[#323232] bg-[#141414] px-2 py-1 focus-within:border-[var(--accent)]">
            <Search className="h-3.5 w-3.5 shrink-0 text-zinc-500" />
            <input
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Filter files..."
              className="w-full bg-transparent text-xs text-white placeholder-zinc-500 focus:outline-none"
            />
          </div>

          <div className="flex flex-wrap gap-1">
            {(['all', 'csharp', 'js', 'roto'] as const).map((k) => {
              const active = filterKind === k;
              const label = k === 'all' ? `All (${counts.all})` : `${KIND_META[k].badge} (${counts[k]})`;
              return (
                <button
                  key={k}
                  type="button"
                  onClick={() => setFilterKind(k)}
                  className={`rounded border px-2 py-0.5 text-[10px] font-medium transition ${
                    active
                      ? 'border-[var(--accent)] bg-[var(--accent)] text-[var(--accent-fg)]'
                      : 'border-[#303030] bg-[#202020] text-zinc-400 hover:text-white'
                  }`}
                >
                  {label}
                </button>
              );
            })}
          </div>

          <div className="grid grid-cols-3 gap-1 pt-0.5">
            {(['csharp', 'js', 'roto'] as const).map((k) => (
              <button
                key={k}
                type="button"
                onClick={() => void handleCreate(k)}
                className="flex items-center justify-center gap-1 rounded border border-[#323232] bg-[#202020] px-1.5 py-1 text-[10px] text-zinc-300 transition hover:border-[var(--accent)] hover:text-white"
              >
                <Plus className="h-3 w-3" />
                <span>{KIND_META[k].badge}</span>
              </button>
            ))}
          </div>

          <button
            type="button"
            onClick={() => setImportOpen((v) => !v)}
            className="flex w-full items-center justify-center gap-1.5 rounded border border-amber-500/30 bg-amber-950/30 px-2 py-1 text-[10px] font-medium text-amber-200 transition hover:border-amber-400 hover:bg-amber-900/40"
          >
            <Download className="h-3 w-3" />
            <span>Import JS / Userscript from URL</span>
          </button>

          {importOpen && (
            <div className="space-y-1.5 rounded border border-[#323232] bg-[#141414] p-2">
              <input
                type="url"
                value={importUrl}
                onChange={(e) => setImportUrl(e.target.value)}
                placeholder="https://example.com/script.user.js"
                className="w-full rounded border border-[#323232] bg-[#1c1c1c] px-2 py-1 font-mono text-[10px] text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
              />
              <input
                type="text"
                value={importSha256}
                onChange={(e) => setImportSha256(e.target.value)}
                placeholder="Expected SHA-256 (optional pin)"
                className="w-full rounded border border-[#323232] bg-[#1c1c1c] px-2 py-1 font-mono text-[10px] text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
              />
              <button
                type="button"
                disabled={importing || !importUrl.trim()}
                onClick={async () => {
                  setImporting(true);
                  setMessage(null);
                  try {
                    const res = await api.importJsAssetFromUrl({
                      url: importUrl.trim(),
                      expectedSha256: importSha256.trim() || null,
                    });
                    await loadList();
                    setSelectedKey(`js:${res.asset.id}`);
                    setImportOpen(false);
                    setImportUrl('');
                    setImportSha256('');
                    setMessage({
                      ok: true,
                      text: `Imported local copy (${Math.round(res.bytes / 1024) || 1} KB). SHA-256: ${res.sha256}`,
                    });
                  } catch (err) {
                    setMessage({
                      ok: false,
                      text: err instanceof Error ? err.message : 'Import failed.',
                    });
                  } finally {
                    setImporting(false);
                  }
                }}
                className="w-full rounded bg-[var(--accent)] px-2 py-1 text-[10px] font-semibold text-[var(--accent-fg)] transition hover:opacity-90 disabled:opacity-40"
              >
                {importing ? 'Downloading & verifying...' : 'Save Local Copy'}
              </button>
            </div>
          )}
        </div>

        <div className="flex-1 overflow-y-auto p-1.5 space-y-0.5">
          {filteredItems.length === 0 ? (
            <div className="p-4 text-center text-xs text-zinc-500">
              {loading ? 'Loading scripts...' : 'No matching scripts.'}
            </div>
          ) : (
            filteredItems.map((item) => {
              const active = item.key === selectedKey;
              const meta = KIND_META[item.kind];
              return (
                <button
                  key={item.key}
                  type="button"
                  onClick={() => setSelectedKey(item.key)}
                  className={`flex w-full items-start gap-2 rounded px-2 py-2 text-left transition ${
                    active
                      ? 'bg-[#2a2d2e] text-white'
                      : 'text-zinc-400 hover:bg-[#222222] hover:text-zinc-200'
                  }`}
                >
                  <span className={`mt-0.5 shrink-0 rounded border px-1 py-0.5 font-mono text-[9px] font-semibold ${meta.badgeClass}`}>
                    {meta.badge}
                  </span>
                  <div className="min-w-0 flex-1">
                    <div className="flex items-center gap-1.5">
                      <span
                        className={`h-1.5 w-1.5 shrink-0 rounded-full ${
                          item.hasError
                            ? 'bg-rose-500'
                            : item.enabled
                              ? 'bg-emerald-400'
                              : 'bg-zinc-600'
                        }`}
                      />
                      <span className="truncate text-xs font-medium">
                        {item.title}
                        {active && dirty ? ' •' : ''}
                      </span>
                    </div>
                    <div className="truncate font-mono text-[10px] text-zinc-500">
                      {item.subtitle}
                    </div>
                  </div>
                </button>
              );
            })
          )}
        </div>
      </aside>

      {/* Main single editor pane */}
      <div className="flex min-w-0 flex-1 flex-col">
        {!selectedItem ? (
          <div className="flex flex-1 flex-col items-center justify-center gap-2 text-zinc-500">
            <Code2 className="h-8 w-8 opacity-40" />
            <p className="text-sm">Select a script from the list or create a new C#, JS, or Roto file.</p>
          </div>
        ) : (
          <>
            {/* Top action toolbar */}
            <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#2a2a2a] bg-[#1a1a1a] px-4 py-2">
              <div className="flex min-w-0 items-center gap-2">
                <span className={`rounded border px-1.5 py-0.5 font-mono text-[10px] font-semibold ${KIND_META[selectedItem.kind].badgeClass}`}>
                  {KIND_META[selectedItem.kind].label}
                </span>
                <span className="truncate text-sm font-semibold text-white">
                  {selectedItem.title}
                </span>
                {dirty && (
                  <span className="rounded bg-amber-950/60 px-1.5 py-0.5 text-[10px] text-amber-300">
                    Unsaved
                  </span>
                )}
              </div>

              <div className="flex items-center gap-2">
                <button
                  type="button"
                  onClick={() => void handleSave()}
                  disabled={saving}
                  className="inline-flex items-center gap-1.5 rounded border border-[#3a3a3a] bg-[#252525] px-3 py-1.5 text-xs font-medium text-white transition hover:border-[var(--accent)] disabled:opacity-50"
                >
                  <Save className="h-3.5 w-3.5" />
                  <span>{selectedItem.kind === 'csharp' ? 'Save Draft' : 'Save & Reload'}</span>
                </button>

                {selectedItem.kind === 'csharp' && (
                  <button
                    type="button"
                    onClick={() => void handlePublishCs()}
                    disabled={saving}
                    className="inline-flex items-center gap-1.5 rounded bg-[var(--accent)] px-3 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:opacity-90 disabled:opacity-50"
                  >
                    <Play className="h-3.5 w-3.5" />
                    <span>Compile &amp; Publish</span>
                  </button>
                )}

                <TwoStepDeleteButton
                  onConfirm={handleDelete}
                  iconOnly
                  ariaLabel="Delete script"
                  label="Delete"
                />
              </div>
            </div>

            {/* Metadata bar per script type */}
            <div className="flex flex-wrap items-center gap-3 border-b border-[#252525] bg-[#161616] px-4 py-2 text-xs">
              {selectedItem.kind === 'csharp' && (
                <>
                  <label className="flex items-center gap-1.5 text-zinc-400">
                    <span>Name</span>
                    <input
                      value={csName}
                      onChange={(e) => { setCsName(e.target.value); setDirty(true); }}
                      className="rounded border border-[#323232] bg-[#1e1e1e] px-2 py-1 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </label>
                  <label className="flex flex-1 min-w-[180px] items-center gap-1.5 text-zinc-400">
                    <span>Description</span>
                    <input
                      value={csDescription}
                      onChange={(e) => { setCsDescription(e.target.value); setDirty(true); }}
                      className="w-full rounded border border-[#323232] bg-[#1e1e1e] px-2 py-1 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </label>
                  <label className="flex items-center gap-1.5 text-zinc-300">
                    <input
                      type="checkbox"
                      checked={csEnabled}
                      onChange={(e) => { setCsEnabled(e.target.checked); setDirty(true); }}
                    />
                    <span>Enabled</span>
                  </label>
                </>
              )}

              {selectedItem.kind === 'js' && (
                <>
                  <label className="flex items-center gap-1.5 text-zinc-400">
                    <span>Slug</span>
                    <input
                      value={jsSlug}
                      onChange={(e) => { setJsSlug(e.target.value); setDirty(true); }}
                      className="w-36 rounded border border-[#323232] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </label>
                  <label className="flex items-center gap-1.5 text-zinc-400">
                    <span>Name</span>
                    <input
                      value={jsName}
                      onChange={(e) => { setJsName(e.target.value); setDirty(true); }}
                      className="w-40 rounded border border-[#323232] bg-[#1e1e1e] px-2 py-1 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </label>
                  <span className="font-mono text-[11px] text-emerald-400">
                    {jsInline ? '<script>...</script>' : `/__mendako/js/${jsSlug || 'slug'}.js`}
                  </span>
                  <button
                    type="button"
                    onClick={() => { setJsInline((v) => !v); setDirty(true); }}
                    title="Switch between external <script src=...> and inline <script>...</script> injection"
                    className={`rounded border px-2 py-0.5 text-[11px] font-medium transition ${
                      jsInline
                        ? 'border-amber-400/60 bg-amber-950/60 text-amber-200'
                        : 'border-[#3a3a3a] bg-[#222222] text-zinc-300 hover:border-[var(--accent)]'
                    }`}
                  >
                    {jsInline ? 'Mode: Inline <script>' : 'Mode: External src='}
                  </button>
                  <label className="ml-auto flex items-center gap-1.5 text-zinc-300">
                    <input
                      type="checkbox"
                      checked={jsEnabled}
                      onChange={(e) => { setJsEnabled(e.target.checked); setDirty(true); }}
                    />
                    <span>Enabled</span>
                  </label>
                </>
              )}

              {selectedItem.kind === 'roto' && (
                <>
                  <label className="flex items-center gap-1.5 text-zinc-400">
                    <span>Name</span>
                    <input
                      value={rotoName}
                      onChange={(e) => { setRotoName(e.target.value); setDirty(true); }}
                      className="w-36 rounded border border-[#323232] bg-[#1e1e1e] px-2 py-1 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </label>
                  <label className="flex items-center gap-1.5 text-zinc-400">
                    <span>Host regex</span>
                    <input
                      value={rotoHostPattern}
                      onChange={(e) => { setRotoHostPattern(e.target.value); setDirty(true); }}
                      className="w-44 rounded border border-[#323232] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </label>
                  <label className="flex items-center gap-1.5 text-zinc-400">
                    <span>Path regex</span>
                    <input
                      value={rotoPathPattern}
                      onChange={(e) => { setRotoPathPattern(e.target.value); setDirty(true); }}
                      placeholder="(optional)"
                      className="w-36 rounded border border-[#323232] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </label>
                  <label className="flex items-center gap-1.5 text-zinc-400">
                    <span>Priority</span>
                    <input
                      type="number"
                      value={rotoPriority}
                      onChange={(e) => { setRotoPriority(Number(e.target.value)); setDirty(true); }}
                      className="w-20 rounded border border-[#323232] bg-[#1e1e1e] px-2 py-1 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </label>
                  <label className="ml-auto flex items-center gap-1.5 text-zinc-300">
                    <input
                      type="checkbox"
                      checked={rotoEnabled}
                      onChange={(e) => { setRotoEnabled(e.target.checked); setDirty(true); }}
                    />
                    <span>Enabled</span>
                  </label>
                </>
              )}
            </div>

            {/* JS one-click presets bar */}
            {selectedItem.kind === 'js' && (
              <div className="flex flex-wrap items-center gap-2 border-b border-[#252525] bg-[#1f1c14] px-4 py-1.5 text-[11px]">
                <span className="inline-flex items-center gap-1 font-medium text-amber-300">
                  <Sparkles className="h-3.5 w-3.5" />
                  JS presets:
                </span>
                {[
                  { label: 'Net Guard (fetch/XHR/iframe)', url: '/vendor/mendako-net-guard.js', slug: 'mendako-net-guard' },
                  { label: 'Ghostery Adblocker (bundle)', url: '/vendor/ghostery-adblocker.js', slug: 'ghostery-adblocker' },
                  { label: 'Ghostery Bridge', url: '/vendor/ghostery-bridge.js', slug: 'ghostery-bridge' },
                  { label: 'GM Userscript Shim', url: '/vendor/mendako-gm-shim.js', slug: 'mendako-gm-shim' },
                ].map((preset) => (
                  <button
                    key={preset.slug}
                    type="button"
                    onClick={async () => {
                      try {
                        const resp = await fetch(preset.url);
                        if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
                        const text = await resp.text();
                        setCode(text);
                        setDirty(true);
                        if (!jsSlug || jsSlug.startsWith('script-')) {
                          setJsSlug(preset.slug);
                        }
                        setMessage({ ok: true, text: `Loaded preset ${preset.label} (${Math.round(text.length / 1024)} KB). Click Save & Reload.` });
                      } catch (err) {
                        setMessage({ ok: false, text: err instanceof Error ? err.message : 'Failed loading preset.' });
                      }
                    }}
                    className="rounded border border-amber-500/30 bg-amber-950/40 px-2 py-0.5 text-amber-200 transition hover:border-amber-400 hover:bg-amber-900/50"
                  >
                    {preset.label}
                  </button>
                ))}
                <span className="ml-auto text-zinc-500">
                  API: <code className="text-zinc-300">window.__mendakoNet</code> · <code className="text-zinc-300">window.GhosteryAdblocker</code>
                </span>
              </div>
            )}

            {/* Roto one-click template bar so users don't have to hand-write Roto syntax */}
            {selectedItem.kind === 'roto' && (
              <div className="flex flex-wrap items-center gap-2 border-b border-[#252525] bg-[#1b1724] px-4 py-1.5 text-[11px]">
                <span className="inline-flex items-center gap-1 text-purple-300 font-medium">
                  <Sparkles className="h-3.5 w-3.5" />
                  Quick Roto templates:
                </span>
                {ROTO_TEMPLATES.map((tpl) => (
                  <button
                    key={tpl.id}
                    type="button"
                    title={tpl.description}
                    onClick={() => {
                      setCode(tpl.code);
                      setDirty(true);
                    }}
                    className="rounded border border-purple-500/30 bg-purple-950/40 px-2 py-0.5 text-purple-200 transition hover:border-purple-400 hover:bg-purple-900/50"
                  >
                    {tpl.label}
                  </button>
                ))}
                <span className="ml-auto text-zinc-500">
                  API: <code className="text-zinc-300">kv_get</code> · <code className="text-zinc-300">kv_set</code> · <code className="text-zinc-300">counter_inc</code> · <code className="text-zinc-300">log_info</code>
                </span>
              </div>
            )}

            {/* Status / Error banner */}
            {(message || selectedItem.errorText) && (
              <div
                className={`flex items-center gap-2 border-b border-[#252525] px-4 py-1.5 text-xs ${
                  message?.ok
                    ? 'bg-emerald-950/40 text-emerald-300'
                    : 'bg-rose-950/40 text-rose-300'
                }`}
              >
                {message?.ok ? (
                  <CheckCircle2 className="h-3.5 w-3.5 shrink-0" />
                ) : (
                  <AlertCircle className="h-3.5 w-3.5 shrink-0" />
                )}
                <span className="truncate font-mono text-[11px]">
                  {message?.text ?? selectedItem.errorText}
                </span>
              </div>
            )}

            {/* Shared Monaco editor */}
            <div className="min-h-0 flex-1 bg-[#1e1e1e]">
              {fileLoading ? (
                <div className="flex h-full items-center justify-center text-xs text-zinc-500">
                  Loading file...
                </div>
              ) : (
                <Editor
                  height="100%"
                  theme="vs-dark"
                  language={KIND_META[selectedItem.kind].monacoLang}
                  beforeMount={registerRotoLanguage}
                  value={code}
                  onChange={(val) => {
                    setCode(val ?? '');
                    setDirty(true);
                  }}
                  options={{
                    fontSize: 13,
                    fontFamily: '"JetBrains Mono", Consolas, "Courier New", monospace',
                    minimap: { enabled: false },
                    scrollBeyondLastLine: false,
                    automaticLayout: true,
                    tabSize: selectedItem.kind === 'csharp' ? 4 : 2,
                    padding: { top: 10 },
                    bracketPairColorization: { enabled: true },
                  }}
                />
              )}
            </div>
          </>
        )}
      </div>
    </div>
  );
}
