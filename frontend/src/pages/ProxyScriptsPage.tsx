import { useCallback, useEffect, useMemo, useState } from 'react';
import Editor, { type BeforeMount } from '@monaco-editor/react';
import {
  Activity,
  AlertCircle,
  Ban,
  CheckCircle2,
  Code2,
  FileCode2,
  Plus,
  RefreshCw,
  Save,
  Search,
  ShieldAlert,
  X,
} from 'lucide-react';
import {
  api,
  type ActiveConnectionDto,
  type ProxyJsAssetDto,
  type ProxyRuleAction,
  type ProxyRuleDto,
  type RotoScriptDto,
  type UpsertProxyJsAssetRequest,
  type UpsertProxyRuleRequest,
  type UpsertRotoScriptRequest,
} from '../api/client';
import { TwoStepDeleteButton } from '../components/TwoStepDeleteButton';

type ProxyScriptsTab = 'rules' | 'js_assets' | 'roto_scripts' | 'connections';

function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  const idx = Math.min(Math.floor(Math.log(bytes) / Math.log(1024)), units.length - 1);
  const value = bytes / Math.pow(1024, idx);
  return `${value >= 100 || idx === 0 ? value.toFixed(0) : value.toFixed(1)} ${units[idx]}`;
}

function formatDuration(ms: number): string {
  if (!Number.isFinite(ms) || ms < 0) return '0 ms';
  if (ms < 1000) return `${Math.round(ms)} ms`;
  const secs = ms / 1000;
  if (secs < 60) return `${secs.toFixed(1)} s`;
  const mins = Math.floor(secs / 60);
  const remSecs = Math.floor(secs % 60);
  return `${mins}m ${remSecs}s`;
}

const ACTION_OPTIONS: { value: ProxyRuleAction; label: string; badge: string }[] = [
  { value: 'modify', label: 'Modify', badge: 'border-sky-500/40 bg-sky-950/40 text-sky-300' },
  { value: 'inject_js', label: 'Inject JS', badge: 'border-emerald-500/40 bg-emerald-950/40 text-emerald-300' },
  { value: 'redirect', label: 'Redirect', badge: 'border-amber-500/40 bg-amber-950/40 text-amber-300' },
  { value: 'block', label: 'Block', badge: 'border-rose-500/40 bg-rose-950/40 text-rose-300' },
];

const INJECT_POSITIONS = [
  { value: 'head_start', label: 'Head Start (<head>...)' },
  { value: 'head_end', label: 'Head End (...</head>)' },
  { value: 'body_start', label: 'Body Start (<body>...)' },
  { value: 'body_end', label: 'Body End (...</body>)' },
];

function getActionBadge(action: string): string {
  return (
    ACTION_OPTIONS.find((a) => a.value === action)?.badge ??
    'border-zinc-600/50 bg-zinc-800/50 text-zinc-300'
  );
}

function formatHeadersJson(headers?: Record<string, string> | null): string {
  if (!headers || Object.keys(headers).length === 0) return '';
  return JSON.stringify(headers, null, 2);
}

function parseHeadersJson(raw: string, label: string): Record<string, string> | null {
  const trimmed = raw.trim();
  if (!trimmed) return null;
  let parsed: unknown;
  try {
    parsed = JSON.parse(trimmed);
  } catch {
    throw new Error(`${label} must be valid JSON (e.g. { "X-Custom": "value" }).`);
  }
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
    throw new Error(`${label} must be a JSON object mapping header names to string values.`);
  }
  const out: Record<string, string> = {};
  for (const [k, v] of Object.entries(parsed as Record<string, unknown>)) {
    if (!k.trim()) continue;
    out[k.trim()] = v === null || v === undefined ? '' : String(v);
  }
  return Object.keys(out).length > 0 ? out : null;
}

function parseCsvList(raw: string): string[] | null {
  const items = raw
    .split(',')
    .map((s) => s.trim())
    .filter((s) => s.length > 0);
  if (items.length === 0) return null;
  return Array.from(new Set(items));
}

const CODE_EDITOR_OPTIONS = {
  fontSize: 13,
  fontFamily: '"JetBrains Mono", Consolas, "Courier New", monospace',
  lineNumbers: 'on',
  minimap: { enabled: false },
  scrollBeyondLastLine: false,
  automaticLayout: true,
  tabSize: 2,
  padding: { top: 10 },
  bracketPairColorization: { enabled: true },
} as const;

const registerRotoLanguage: BeforeMount = (monaco) => {
  if (monaco.languages.getLanguages().some((lang: { id: string }) => lang.id === 'roto')) {
    return;
  }

  monaco.languages.register({ id: 'roto' });

  monaco.languages.setLanguageConfiguration('roto', {
    comments: {
      lineComment: '//',
      blockComment: ['/*', '*/'],
    },
    brackets: [
      ['{', '}'],
      ['[', ']'],
      ['(', ')'],
    ],
    autoClosingPairs: [
      { open: '{', close: '}' },
      { open: '[', close: ']' },
      { open: '(', close: ')' },
      { open: '"', close: '"', notIn: ['string'] },
    ],
    surroundingPairs: [
      { open: '{', close: '}' },
      { open: '[', close: ']' },
      { open: '(', close: ')' },
      { open: '"', close: '"' },
    ],
  });

  monaco.languages.setMonarchTokensProvider('roto', {
    keywords: [
      'fn',
      'let',
      'const',
      'if',
      'else',
      'match',
      'return',
      'import',
      'record',
      'enum',
      'filtermap',
      'filter',
      'accept',
      'reject',
      'true',
      'false',
      'in',
    ],
    typeKeywords: [
      'String',
      'bool',
      'u8',
      'u16',
      'u32',
      'u64',
      'i32',
      'i64',
      'IpAddr',
      'Prefix',
      'Option',
      'Result',
      'List',
    ],
    operators: ['=', '>', '<', '!', '==', '<=', '>=', '!=', '&&', '||', '+', '-', '*', '/', '%', '->', '=>'],
    symbols: /[=><!~?:&|+\-*/^%]+/,
    escapes: /\\(?:[abfnrtv\\"']|x[0-9A-Fa-f]{2}|u\{[0-9A-Fa-f]+\})/,
    tokenizer: {
      root: [
        [
          /[a-zA-Z_][\w$]*/,
          {
            cases: {
              '@keywords': 'keyword',
              '@typeKeywords': 'type.identifier',
              '@default': 'identifier',
            },
          },
        ],
        { include: '@whitespace' },
        [/[{}()\[\]]/, '@brackets'],
        [/@symbols/, { cases: { '@operators': 'operator', '@default': '' } }],
        [/0[xX][0-9a-fA-F_]+/, 'number.hex'],
        [/0[bB][01_]+/, 'number.binary'],
        [/\d[\d_]*(\.\d[\d_]*)?/, 'number'],
        [/[;,.]/, 'delimiter'],
        [/"([^"\\]|\\.)*$/, 'string.invalid'],
        [/"/, { token: 'string.quote', bracket: '@open', next: '@string' }],
      ],
      comment: [
        [/[^/*]+/, 'comment'],
        [/\/\*/, 'comment', '@push'],
        [/\*\//, 'comment', '@pop'],
        [/[/*]/, 'comment'],
      ],
      string: [
        [/[^\\"]+/, 'string'],
        [/@escapes/, 'string.escape'],
        [/\\./, 'string.escape.invalid'],
        [/"/, { token: 'string.quote', bracket: '@close', next: '@pop' }],
      ],
      whitespace: [
        [/[ \t\r\n]+/, 'white'],
        [/\/\*/, 'comment', '@comment'],
        [/\/\/.*$/, 'comment'],
      ],
    },
  });

  monaco.languages.registerCompletionItemProvider('roto', {
    triggerCharacters: ['.', ' '],
    provideCompletionItems: (model: Parameters<typeof monaco.editor.createModel>[0] extends never ? never : any, position: any) => {
      const word = model.getWordUntilPosition(position);
      const range = {
        startLineNumber: position.lineNumber,
        endLineNumber: position.lineNumber,
        startColumn: word.startColumn,
        endColumn: word.endColumn,
      };
      const suggestions = [
        {
          label: 'fn allow',
          kind: monaco.languages.CompletionItemKind.Snippet,
          insertText: 'fn allow(url: String) -> bool {\n  !url.contains("${1:/admin}")\n}',
          insertTextRules: monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet,
          documentation: 'Block request (403) when returning false',
          range,
        },
        {
          label: 'fn rewrite',
          kind: monaco.languages.CompletionItemKind.Snippet,
          insertText: 'fn rewrite(url: String) -> String {\n  "${1:/new-path}"\n}',
          insertTextRules: monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet,
          documentation: 'Return /path to rewrite or https://... to 302 redirect',
          range,
        },
        ...['contains', 'starts_with', 'ends_with', 'len', 'is_empty'].map((m) => ({
          label: m,
          kind: monaco.languages.CompletionItemKind.Method,
          insertText: m === 'len' || m === 'is_empty' ? `${m}()` : `${m}("\${1}")`,
          insertTextRules: monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet,
          range,
        })),
        ...['String', 'bool', 'u8', 'u16', 'u32', 'u64', 'i32', 'i64', 'IpAddr', 'Prefix', 'Option', 'Result', 'List'].map((t) => ({
          label: t,
          kind: monaco.languages.CompletionItemKind.TypeParameter,
          insertText: t,
          range,
        })),
        ...['fn', 'let', 'const', 'if', 'else', 'match', 'return', 'true', 'false', 'accept', 'reject', 'filter', 'filtermap'].map((kw) => ({
          label: kw,
          kind: monaco.languages.CompletionItemKind.Keyword,
          insertText: kw,
          range,
        })),
      ];
      return { suggestions };
    },
  });
};

export function ProxyScriptsPage({ fixedTab }: { fixedTab?: ProxyScriptsTab } = {}) {
  const [activeTab, setActiveTab] = useState<ProxyScriptsTab>(fixedTab ?? 'rules');
  useEffect(() => {
    if (fixedTab) {
      setActiveTab(fixedTab);
    }
  }, [fixedTab]);
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [feedback, setFeedback] = useState<{ ok: boolean; text: string } | null>(null);

  // Loaded data
  const [rules, setRules] = useState<ProxyRuleDto[]>([]);
  const [jsAssets, setJsAssets] = useState<ProxyJsAssetDto[]>([]);
  const [rotoScripts, setRotoScripts] = useState<RotoScriptDto[]>([]);
  const [rotoCompileErrors, setRotoCompileErrors] = useState<Record<string, string>>({});
  const [connections, setConnections] = useState<ActiveConnectionDto[]>([]);
  const [connectionsLoading, setConnectionsLoading] = useState(false);
  const [autoRefreshConns, setAutoRefreshConns] = useState(true);
  const [killingConnId, setKillingConnId] = useState<number | null>(null);
  const [throttleBwKbps, setThrottleBwKbps] = useState(256);
  const [throttleLatencyMs, setThrottleLatencyMs] = useState(150);
  const [throttleJitterMs, setThrottleJitterMs] = useState(30);
  const [throttleStallBytes, setThrottleStallBytes] = useState(0);

  // Search filters
  const [ruleSearch, setRuleSearch] = useState('');
  const [assetSearch, setAssetSearch] = useState('');
  const [scriptSearch, setScriptSearch] = useState('');

  // Rule form state
  const [selectedRuleId, setSelectedRuleId] = useState<string | null>(null);
  const [ruleName, setRuleName] = useState('');
  const [ruleEnabled, setRuleEnabled] = useState(true);
  const [rulePriority, setRulePriority] = useState(100);
  const [ruleHostPattern, setRuleHostPattern] = useState('.*');
  const [rulePathPattern, setRulePathPattern] = useState('');
  const [ruleAction, setRuleAction] = useState<ProxyRuleAction>('modify');
  const [ruleBlockStatus, setRuleBlockStatus] = useState(403);
  const [ruleBlockBody, setRuleBlockBody] = useState('Blocked by proxy rule.');
  const [ruleRedirectUrl, setRuleRedirectUrl] = useState('');
  const [ruleRedirectStatus, setRuleRedirectStatus] = useState(302);
  const [ruleRewriteFrom, setRuleRewriteFrom] = useState('');
  const [ruleRewriteTo, setRuleRewriteTo] = useState('');
  const [ruleSetReqHeaders, setRuleSetReqHeaders] = useState('');
  const [ruleRmReqHeaders, setRuleRmReqHeaders] = useState('');
  const [ruleSetRespHeaders, setRuleSetRespHeaders] = useState('');
  const [ruleRmRespHeaders, setRuleRmRespHeaders] = useState('');
  const [ruleInjectSlugsRaw, setRuleInjectSlugsRaw] = useState('');
  const [ruleInjectPosition, setRuleInjectPosition] = useState('head_end');
  const [ruleStripCsp, setRuleStripCsp] = useState(false);
  const [ruleReplaceEnabled, setRuleReplaceEnabled] = useState(false);
  const [ruleReplaceFind, setRuleReplaceFind] = useState('');
  const [ruleReplaceWith, setRuleReplaceWith] = useState('');

  // JS Asset form state
  const [selectedAssetId, setSelectedAssetId] = useState<string | null>(null);
  const [assetSlug, setAssetSlug] = useState('');
  const [assetName, setAssetName] = useState('');
  const [assetEnabled, setAssetEnabled] = useState(true);
  const [assetContentType, setAssetContentType] = useState('application/javascript; charset=utf-8');
  const [assetCacheControl, setAssetCacheControl] = useState('public, max-age=300');
  const [assetContent, setAssetContent] = useState('');

  // Roto Script form state
  const [selectedScriptId, setSelectedScriptId] = useState<string | null>(null);
  const [scriptName, setScriptName] = useState('');
  const [scriptEnabled, setScriptEnabled] = useState(true);
  const [scriptPriority, setScriptPriority] = useState(100);
  const [scriptHostPattern, setScriptHostPattern] = useState('.*');
  const [scriptPathPattern, setScriptPathPattern] = useState('');
  const [scriptSource, setScriptSource] = useState('');
  const [scriptCompileError, setScriptCompileError] = useState<string | null>(null);

  const loadAll = useCallback(async () => {
    setLoading(true);
    try {
      const [rulesData, assetsData, scriptsData, compileErrorsData] = await Promise.all([
        api.getProxyRules(),
        api.getJsAssets(),
        api.getRotoScripts(),
        api.getRotoCompileErrors().catch(() => ({}) as Record<string, string>),
      ]);
      setRules([...rulesData].sort((a, b) => a.priority - b.priority || a.name.localeCompare(b.name)));
      setJsAssets([...assetsData].sort((a, b) => a.slug.localeCompare(b.slug)));
      setRotoScripts(
        [...scriptsData].sort((a, b) => a.priority - b.priority || a.name.localeCompare(b.name)),
      );
      setRotoCompileErrors(compileErrorsData ?? {});
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to load proxy rules & scripts.',
      });
    } finally {
      setLoading(false);
    }
  }, []);

  const loadConnections = useCallback(async (quiet = false) => {
    if (!quiet) setConnectionsLoading(true);
    try {
      const data = await api.getActiveConnections();
      setConnections(data);
    } catch (err) {
      if (!quiet) {
        setFeedback({
          ok: false,
          text: err instanceof Error ? err.message : 'Failed to load live connections.',
        });
      }
    } finally {
      if (!quiet) setConnectionsLoading(false);
    }
  }, []);

  const handleToggleThrottle = async (conn: ActiveConnectionDto) => {
    try {
      const next = conn.throttled
        ? { bandwidth_kbps: 0, latency_ms: 0, jitter_ms: 0, stall_after_bytes: 0 }
        : {
            bandwidth_kbps: Math.max(0, Number(throttleBwKbps) || 0),
            latency_ms: Math.max(0, Number(throttleLatencyMs) || 0),
            jitter_ms: Math.max(0, Number(throttleJitterMs) || 0),
            stall_after_bytes: Math.max(0, Number(throttleStallBytes) || 0),
          };
      await api.setConnectionDegradation(conn.id, next);
      setConnections((prev) =>
        prev.map((c) => (c.id === conn.id ? { ...c, throttled: !conn.throttled } : c)),
      );
      setFeedback({
        ok: true,
        text: conn.throttled
          ? `Cleared throttling on connection #${conn.id}.`
          : `Applied shaping (${next.bandwidth_kbps} kbps, +${next.latency_ms}ms ±${next.jitter_ms}ms) to #${conn.id}.`,
      });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : `Failed to update throttling on #${conn.id}.`,
      });
    }
  };

  const handleKillConnection = async (connId: number) => {
    setKillingConnId(connId);
    try {
      await api.killActiveConnection(connId);
      setConnections((prev) => prev.filter((c) => c.id !== connId));
      setFeedback({ ok: true, text: `Terminated connection #${connId}.` });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : `Failed to kill connection #${connId}.`,
      });
    } finally {
      setKillingConnId(null);
    }
  };

  useEffect(() => {
    void loadAll();
  }, [loadAll]);

  useEffect(() => {
    if (activeTab !== 'connections') return;
    void loadConnections();
    if (!autoRefreshConns) return;
    const timer = window.setInterval(() => {
      void loadConnections(true);
    }, 2000);
    return () => window.clearInterval(timer);
  }, [activeTab, autoRefreshConns, loadConnections]);

  // --- Rule helpers ---
  const resetRuleForm = () => {
    setSelectedRuleId(null);
    setRuleName('');
    setRuleEnabled(true);
    setRulePriority(100);
    setRuleHostPattern('.*');
    setRulePathPattern('');
    setRuleAction('modify');
    setRuleBlockStatus(403);
    setRuleBlockBody('Blocked by proxy rule.');
    setRuleRedirectUrl('');
    setRuleRedirectStatus(302);
    setRuleRewriteFrom('');
    setRuleRewriteTo('');
    setRuleSetReqHeaders('');
    setRuleRmReqHeaders('');
    setRuleSetRespHeaders('');
    setRuleRmRespHeaders('');
    setRuleInjectSlugsRaw('');
    setRuleInjectPosition('head_end');
    setRuleStripCsp(false);
    setRuleReplaceEnabled(false);
    setRuleReplaceFind('');
    setRuleReplaceWith('');
  };

  const selectRule = (rule: ProxyRuleDto) => {
    setSelectedRuleId(rule.id);
    setRuleName(rule.name);
    setRuleEnabled(rule.enabled);
    setRulePriority(rule.priority);
    setRuleHostPattern(rule.hostPattern || '.*');
    setRulePathPattern(rule.pathPattern ?? '');
    const normalizedAction: ProxyRuleAction =
      rule.action === 'block' ||
      rule.action === 'redirect' ||
      rule.action === 'modify' ||
      rule.action === 'inject_js'
        ? rule.action
        : 'modify';
    setRuleAction(normalizedAction);
    setRuleBlockStatus(rule.blockStatus ?? 403);
    setRuleBlockBody(rule.blockBody ?? '');
    setRuleRedirectUrl(rule.redirectUrl ?? '');
    setRuleRedirectStatus(rule.redirectStatus ?? 302);
    setRuleRewriteFrom(rule.rewritePathFrom ?? '');
    setRuleRewriteTo(rule.rewritePathTo ?? '');
    setRuleSetReqHeaders(formatHeadersJson(rule.setRequestHeaders));
    setRuleRmReqHeaders((rule.removeRequestHeaders ?? []).join(', '));
    setRuleSetRespHeaders(formatHeadersJson(rule.setResponseHeaders));
    setRuleRmRespHeaders((rule.removeResponseHeaders ?? []).join(', '));
    setRuleInjectSlugsRaw((rule.injectJsSlugs ?? []).join(', '));
    setRuleInjectPosition(rule.injectPosition || 'head_end');
    setRuleStripCsp(Boolean(rule.stripCsp));
    setRuleReplaceEnabled(Boolean(rule.replaceBodyEnabled));
    setRuleReplaceFind(rule.replaceBodyFind ?? '');
    setRuleReplaceWith(rule.replaceBodyWith ?? '');
  };

  const selectedRuleSlugs = useMemo(() => {
    return new Set(parseCsvList(ruleInjectSlugsRaw) ?? []);
  }, [ruleInjectSlugsRaw]);

  const toggleRuleSlug = (slug: string) => {
    const current = parseCsvList(ruleInjectSlugsRaw) ?? [];
    const next = current.includes(slug)
      ? current.filter((s) => s !== slug)
      : [...current, slug];
    setRuleInjectSlugsRaw(next.join(', '));
  };

  const handleSaveRule = async () => {
    if (!ruleName.trim()) {
      setFeedback({ ok: false, text: 'Rule name is required.' });
      return;
    }
    if (!ruleHostPattern.trim()) {
      setFeedback({ ok: false, text: 'Host pattern (regex) is required.' });
      return;
    }
    if (ruleAction === 'redirect' && !ruleRedirectUrl.trim()) {
      setFeedback({ ok: false, text: 'Redirect URL is required for redirect rules.' });
      return;
    }

    let payload: UpsertProxyRuleRequest;
    try {
      payload = {
        name: ruleName.trim(),
        enabled: ruleEnabled,
        priority: Number.isFinite(rulePriority) ? rulePriority : 100,
        hostPattern: ruleHostPattern.trim(),
        pathPattern: rulePathPattern.trim() || null,
        action: ruleAction,
        blockStatus: ruleAction === 'block' ? ruleBlockStatus : null,
        blockBody: ruleAction === 'block' ? ruleBlockBody : null,
        redirectUrl: ruleAction === 'redirect' ? ruleRedirectUrl.trim() : null,
        redirectStatus: ruleAction === 'redirect' ? ruleRedirectStatus : null,
        rewritePathFrom: ruleAction === 'modify' ? ruleRewriteFrom.trim() || null : null,
        rewritePathTo: ruleAction === 'modify' ? ruleRewriteTo.trim() || null : null,
        setRequestHeaders:
          ruleAction === 'modify' ? parseHeadersJson(ruleSetReqHeaders, 'Set Request Headers') : null,
        removeRequestHeaders: ruleAction === 'modify' ? parseCsvList(ruleRmReqHeaders) : null,
        setResponseHeaders:
          ruleAction === 'modify' ? parseHeadersJson(ruleSetRespHeaders, 'Set Response Headers') : null,
        removeResponseHeaders: ruleAction === 'modify' ? parseCsvList(ruleRmRespHeaders) : null,
        injectJsSlugs: ruleAction === 'inject_js' ? parseCsvList(ruleInjectSlugsRaw) : null,
        injectPosition: ruleAction === 'inject_js' ? ruleInjectPosition : null,
        stripCsp: ruleAction === 'modify' || ruleAction === 'inject_js' ? ruleStripCsp : false,
        replaceBodyEnabled: ruleAction === 'modify' ? ruleReplaceEnabled : false,
        replaceBodyFind:
          ruleAction === 'modify' && ruleReplaceEnabled ? ruleReplaceFind : null,
        replaceBodyWith:
          ruleAction === 'modify' && ruleReplaceEnabled ? ruleReplaceWith : null,
      };
    } catch (err) {
      setFeedback({ ok: false, text: err instanceof Error ? err.message : 'Invalid rule fields.' });
      return;
    }

    setSaving(true);
    setFeedback(null);
    try {
      const saved = selectedRuleId
        ? await api.updateProxyRule(selectedRuleId, payload)
        : await api.createProxyRule(payload);
      await loadAll();
      selectRule(saved);
      setFeedback({ ok: true, text: `Saved rule "${saved.name}".` });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save proxy rule.',
      });
    } finally {
      setSaving(false);
    }
  };

  const handleDeleteRule = async () => {
    if (!selectedRuleId) return;
    setSaving(true);
    setFeedback(null);
    try {
      await api.deleteProxyRule(selectedRuleId);
      resetRuleForm();
      await loadAll();
      setFeedback({ ok: true, text: 'Proxy rule deleted.' });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete proxy rule.',
      });
    } finally {
      setSaving(false);
    }
  };

  // --- JS Asset helpers ---
  const syncIdInUrl = useCallback((id: string | null) => {
    try {
      const url = new URL(window.location.href);
      if (id) {
        url.searchParams.set('id', id);
      } else {
        url.searchParams.delete('id');
      }
      window.history.replaceState({}, '', `${url.pathname}${url.search}${url.hash}`);
    } catch {
      // ignore invalid URL environments
    }
  }, []);

  const resetAssetForm = () => {
    setSelectedAssetId(null);
    setAssetSlug('');
    setAssetName('');
    setAssetEnabled(true);
    setAssetContentType('application/javascript; charset=utf-8');
    setAssetCacheControl('public, max-age=300');
    setAssetContent('');
    syncIdInUrl(null);
  };

  const selectAsset = useCallback((asset: ProxyJsAssetDto) => {
    setSelectedAssetId(asset.id);
    setAssetSlug(asset.slug);
    setAssetName(asset.name);
    setAssetEnabled(asset.enabled);
    setAssetContentType(asset.contentType || 'application/javascript; charset=utf-8');
    setAssetCacheControl(asset.cacheControl || 'public, max-age=300');
    setAssetContent(asset.content);
    syncIdInUrl(asset.id);
  }, [syncIdInUrl]);

  const handleSaveAsset = async () => {
    const cleanSlug = assetSlug.trim();
    if (!cleanSlug) {
      setFeedback({ ok: false, text: 'Asset slug is required.' });
      return;
    }
    if (!assetName.trim()) {
      setFeedback({ ok: false, text: 'Asset name is required.' });
      return;
    }

    const payload: UpsertProxyJsAssetRequest = {
      slug: cleanSlug,
      name: assetName.trim(),
      enabled: assetEnabled,
      contentType: assetContentType.trim() || 'application/javascript; charset=utf-8',
      cacheControl: assetCacheControl.trim() || 'public, max-age=300',
      content: assetContent,
    };

    setSaving(true);
    setFeedback(null);
    try {
      const saved = selectedAssetId
        ? await api.updateJsAsset(selectedAssetId, payload)
        : await api.createJsAsset(payload);
      await loadAll();
      selectAsset(saved);
      setFeedback({ ok: true, text: `Saved JS asset "${saved.slug}".` });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save JS asset.',
      });
    } finally {
      setSaving(false);
    }
  };

  const handleDeleteAsset = async () => {
    if (!selectedAssetId) return;
    setSaving(true);
    setFeedback(null);
    try {
      await api.deleteJsAsset(selectedAssetId);
      resetAssetForm();
      await loadAll();
      setFeedback({ ok: true, text: 'JS asset deleted.' });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete JS asset.',
      });
    } finally {
      setSaving(false);
    }
  };

  // --- Roto Script helpers ---
  const resetScriptForm = () => {
    setSelectedScriptId(null);
    setScriptName('');
    setScriptEnabled(true);
    setScriptPriority(100);
    setScriptHostPattern('.*');
    setScriptPathPattern('');
    setScriptSource('');
    setScriptCompileError(null);
    syncIdInUrl(null);
  };

  const selectScript = useCallback((script: RotoScriptDto) => {
    setSelectedScriptId(script.id);
    setScriptName(script.name);
    setScriptEnabled(script.enabled);
    setScriptPriority(script.priority);
    setScriptHostPattern(script.hostPattern || '.*');
    setScriptPathPattern(script.pathPattern ?? '');
    setScriptSource(script.source);
    setScriptCompileError(script.lastCompileError ?? null);
    syncIdInUrl(script.id);
  }, [syncIdInUrl]);

  useEffect(() => {
    const idFromUrl = new URLSearchParams(window.location.search).get('id');
    if (!idFromUrl) return;
    if (activeTab === 'js_assets' && !selectedAssetId) {
      const found = jsAssets.find((a) => a.id === idFromUrl);
      if (found) selectAsset(found);
    } else if (activeTab === 'roto_scripts' && !selectedScriptId) {
      const found = rotoScripts.find((s) => s.id === idFromUrl);
      if (found) selectScript(found);
    }
  }, [activeTab, jsAssets, rotoScripts, selectedAssetId, selectedScriptId, selectAsset, selectScript]);

  const handleSaveScript = async () => {
    if (!scriptName.trim()) {
      setFeedback({ ok: false, text: 'Script name is required.' });
      return;
    }
    if (!scriptHostPattern.trim()) {
      setFeedback({ ok: false, text: 'Host pattern (regex) is required.' });
      return;
    }

    const payload: UpsertRotoScriptRequest = {
      name: scriptName.trim(),
      enabled: scriptEnabled,
      priority: Number.isFinite(scriptPriority) ? scriptPriority : 100,
      hostPattern: scriptHostPattern.trim(),
      pathPattern: scriptPathPattern.trim() || null,
      source: scriptSource,
      lastCompileError: null,
    };

    setSaving(true);
    setFeedback(null);
    try {
      const saved = selectedScriptId
        ? await api.updateRotoScript(selectedScriptId, payload)
        : await api.createRotoScript(payload);
      await loadAll();
      const liveErrors = await api.getRotoCompileErrors().catch(() => ({}) as Record<string, string>);
      setRotoCompileErrors(liveErrors ?? {});
      selectScript(saved);
      const liveErr = liveErrors[saved.id] ?? liveErrors[saved.name] ?? null;
      if (liveErr) {
        setScriptCompileError(liveErr);
      }
      setFeedback({ ok: true, text: `Saved Roto script "${saved.name}".` });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save Roto script.',
      });
    } finally {
      setSaving(false);
    }
  };

  const handleDeleteScript = async () => {
    if (!selectedScriptId) return;
    setSaving(true);
    setFeedback(null);
    try {
      await api.deleteRotoScript(selectedScriptId);
      resetScriptForm();
      await loadAll();
      setFeedback({ ok: true, text: 'Roto script deleted.' });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete Roto script.',
      });
    } finally {
      setSaving(false);
    }
  };

  const filteredRules = useMemo(() => {
    const q = ruleSearch.trim().toLowerCase();
    if (!q) return rules;
    return rules.filter(
      (r) =>
        r.name.toLowerCase().includes(q) ||
        r.hostPattern.toLowerCase().includes(q) ||
        (r.pathPattern ?? '').toLowerCase().includes(q) ||
        r.action.toLowerCase().includes(q),
    );
  }, [rules, ruleSearch]);

  const filteredAssets = useMemo(() => {
    const q = assetSearch.trim().toLowerCase();
    if (!q) return jsAssets;
    return jsAssets.filter(
      (a) => a.slug.toLowerCase().includes(q) || a.name.toLowerCase().includes(q),
    );
  }, [jsAssets, assetSearch]);

  const filteredScripts = useMemo(() => {
    const q = scriptSearch.trim().toLowerCase();
    if (!q) return rotoScripts;
    return rotoScripts.filter(
      (s) =>
        s.name.toLowerCase().includes(q) ||
        s.hostPattern.toLowerCase().includes(q) ||
        (s.pathPattern ?? '').toLowerCase().includes(q),
    );
  }, [rotoScripts, scriptSearch]);

  const getScriptCompileError = useCallback(
    (script: RotoScriptDto): string | null =>
      rotoCompileErrors[script.id] ??
      rotoCompileErrors[script.name] ??
      script.lastCompileError ??
      null,
    [rotoCompileErrors],
  );

  const activeScriptCompileError =
    (selectedScriptId ? rotoCompileErrors[selectedScriptId] : undefined) ??
    (scriptName.trim() ? rotoCompileErrors[scriptName.trim()] : undefined) ??
    scriptCompileError;

  const previewSlug = assetSlug.trim() || 'my-script';

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-hidden bg-[#1e1e1e]">
      {/* Tab bar & refresh */}
      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#2b2b2b] bg-[#181818] px-4 py-2">
        {!fixedTab ? (
        <div className="flex items-center gap-1">
          <button
            type="button"
            onClick={() => setActiveTab('rules')}
            className={`inline-flex items-center gap-1.5 rounded px-3 py-1.5 text-xs font-medium transition ${
              activeTab === 'rules'
                ? 'bg-[var(--accent)] text-[var(--accent-fg)]'
                : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
            }`}
          >
            <ShieldAlert className="h-3.5 w-3.5" aria-hidden="true" />
            Rules
            <span className="ml-0.5 rounded bg-black/25 px-1.5 py-0.5 text-[10px]">
              {rules.length}
            </span>
          </button>

          <button
            type="button"
            onClick={() => setActiveTab('js_assets')}
            className={`inline-flex items-center gap-1.5 rounded px-3 py-1.5 text-xs font-medium transition ${
              activeTab === 'js_assets'
                ? 'bg-[var(--accent)] text-[var(--accent-fg)]'
                : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
            }`}
          >
            <FileCode2 className="h-3.5 w-3.5" aria-hidden="true" />
            JS Assets
            <span className="ml-0.5 rounded bg-black/25 px-1.5 py-0.5 text-[10px]">
              {jsAssets.length}
            </span>
          </button>

          <button
            type="button"
            onClick={() => setActiveTab('roto_scripts')}
            className={`inline-flex items-center gap-1.5 rounded px-3 py-1.5 text-xs font-medium transition ${
              activeTab === 'roto_scripts'
                ? 'bg-[var(--accent)] text-[var(--accent-fg)]'
                : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
            }`}
          >
            <Code2 className="h-3.5 w-3.5" aria-hidden="true" />
            Roto Scripts
            <span className="ml-0.5 rounded bg-black/25 px-1.5 py-0.5 text-[10px]">
              {rotoScripts.length}
            </span>
          </button>

          <button
            type="button"
            onClick={() => setActiveTab('connections')}
            className={`inline-flex items-center gap-1.5 rounded px-3 py-1.5 text-xs font-medium transition ${
              activeTab === 'connections'
                ? 'bg-[var(--accent)] text-[var(--accent-fg)]'
                : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
            }`}
          >
            <Activity className="h-3.5 w-3.5" aria-hidden="true" />
            Live Connections
            <span className="ml-0.5 rounded bg-black/25 px-1.5 py-0.5 text-[10px]">
              {connections.length}
            </span>
          </button>
        </div>
        ) : (
          <div className="text-xs font-semibold uppercase tracking-wider text-zinc-300">
            {fixedTab === 'rules' && 'Proxy Rules'}
            {fixedTab === 'js_assets' && 'JS Assets (*.internal-proxy)'}
            {fixedTab === 'roto_scripts' && 'Roto Scripts (Cranelift JIT)'}
            {fixedTab === 'connections' && 'Live MITM Connections'}
          </div>
        )}

        <button
          type="button"
          onClick={() => void loadAll()}
          disabled={loading}
          className="btn-secondary"
        >
          <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} aria-hidden="true" />
          Reload
        </button>
      </div>

      {feedback && (
        <div
          className={`flex items-center justify-between gap-2 border-b px-4 py-2 text-xs ${
            feedback.ok
              ? 'border-emerald-700/50 bg-emerald-950/30 text-emerald-200'
              : 'border-red-700/50 bg-red-950/30 text-red-200'
          }`}
        >
          <div className="flex items-center gap-2">
            {feedback.ok ? (
              <CheckCircle2 className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
            ) : (
              <AlertCircle className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
            )}
            <span>{feedback.text}</span>
          </div>
          <button
            type="button"
            onClick={() => setFeedback(null)}
            className="rounded p-0.5 text-zinc-400 hover:bg-black/20 hover:text-white"
            aria-label="Dismiss message"
          >
            <X className="h-3.5 w-3.5" aria-hidden="true" />
          </button>
        </div>
      )}

      {/* TAB 1: RULES */}
      {activeTab === 'rules' && (
        <div className="grid min-h-0 flex-1 grid-cols-1 overflow-hidden lg:grid-cols-[320px_1fr]">
          {/* Left list */}
          <aside className="flex min-h-0 flex-col border-b border-[#2b2b2b] bg-[#181818] lg:border-b-0 lg:border-r">
            <div className="space-y-2 border-b border-[#2b2b2b] p-3">
              <div className="flex items-center justify-between">
                <span className="text-xs font-semibold text-zinc-200">Proxy Rules</span>
                <button type="button" onClick={resetRuleForm} className="btn-primary py-1">
                  <Plus className="h-3 w-3" aria-hidden="true" />
                  New Rule
                </button>
              </div>
              <div className="relative">
                <Search className="pointer-events-none absolute left-2.5 top-2 h-3.5 w-3.5 text-zinc-500" />
                <input
                  type="text"
                  value={ruleSearch}
                  onChange={(e) => setRuleSearch(e.target.value)}
                  placeholder="Filter rules..."
                  className="ui-input pl-8"
                />
              </div>
            </div>
            <div className="min-h-0 flex-1 space-y-1 overflow-y-auto p-2">
              {filteredRules.length === 0 ? (
                <div className="px-3 py-6 text-center text-xs text-zinc-500">
                  {rules.length === 0 ? 'No proxy rules yet.' : 'No matching rules.'}
                </div>
              ) : (
                filteredRules.map((rule) => (
                  <button
                    key={rule.id}
                    type="button"
                    onClick={() => selectRule(rule)}
                    className={`w-full rounded border px-2.5 py-2 text-left transition ${
                      selectedRuleId === rule.id
                        ? 'border-[var(--accent)] bg-[#252826]'
                        : 'border-transparent bg-[#1f1f1f] hover:border-[#3c3c3c] hover:bg-[#242424]'
                    }`}
                  >
                    <div className="flex items-center justify-between gap-2">
                      <span
                        className={`truncate text-xs font-medium ${
                          rule.enabled ? 'text-white' : 'text-zinc-500 line-through'
                        }`}
                      >
                        {rule.name}
                      </span>
                      <span className="shrink-0 rounded border border-[#333] bg-[#141414] px-1.5 py-0.5 font-mono text-[10px] text-zinc-400">
                        #{rule.priority}
                      </span>
                    </div>
                    <div className="mt-1 flex items-center gap-1.5">
                      <span
                        className={`rounded border px-1.5 py-0.5 text-[10px] font-medium uppercase ${getActionBadge(rule.action)}`}
                      >
                        {rule.action}
                      </span>
                      <span className="truncate font-mono text-[10px] text-zinc-400">
                        {rule.hostPattern}
                        {rule.pathPattern ? ` ${rule.pathPattern}` : ''}
                      </span>
                    </div>
                  </button>
                ))
              )}
            </div>
          </aside>

          {/* Right form */}
          <div className="min-h-0 flex-1 overflow-y-auto p-4 lg:p-6">
            <div className="mx-auto max-w-3xl space-y-4">
              <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#2b2b2b] pb-3">
                <div>
                  <h2 className="text-sm font-semibold text-white">
                    {selectedRuleId ? `Edit Rule: ${ruleName || selectedRuleId}` : 'New Proxy Rule'}
                  </h2>
                  <p className="text-[11px] text-zinc-400">
                    Matches HTTP/HTTPS traffic inside the MITM proxy by host and optional path regex.
                  </p>
                </div>
                <div className="flex items-center gap-2">
                  {selectedRuleId && (
                    <TwoStepDeleteButton
                      onConfirm={handleDeleteRule}
                      disabled={saving}
                      label="Delete"
                    />
                  )}
                  <button
                    type="button"
                    onClick={() => void handleSaveRule()}
                    disabled={saving}
                    className="btn-primary"
                  >
                    <Save className="h-3.5 w-3.5" aria-hidden="true" />
                    {saving ? 'Saving...' : 'Save Rule'}
                  </button>
                </div>
              </div>

              <div className="ui-card space-y-4 p-4">
                <div className="grid grid-cols-1 gap-3 sm:grid-cols-[1fr_110px_auto]">
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">Name</span>
                    <input
                      type="text"
                      value={ruleName}
                      onChange={(e) => setRuleName(e.target.value)}
                      placeholder="e.g. Inject helper script"
                      className="ui-input"
                    />
                  </label>
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">Priority</span>
                    <input
                      type="number"
                      value={rulePriority}
                      onChange={(e) => setRulePriority(Number(e.target.value))}
                      className="ui-input font-mono"
                    />
                  </label>
                  <label className="flex items-end gap-2 pb-1.5 text-xs text-zinc-200">
                    <input
                      type="checkbox"
                      checked={ruleEnabled}
                      onChange={(e) => setRuleEnabled(e.target.checked)}
                      className="h-4 w-4 rounded border-[#3c3c3c] bg-[#141414] accent-[var(--accent)]"
                    />
                    <span>Enabled</span>
                  </label>
                </div>

                <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">
                      Host Pattern (regex)
                    </span>
                    <input
                      type="text"
                      value={ruleHostPattern}
                      onChange={(e) => setRuleHostPattern(e.target.value)}
                      placeholder=".*\\.example\\.com$"
                      className="ui-input font-mono"
                    />
                  </label>
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">
                      Path Pattern (regex, optional)
                    </span>
                    <input
                      type="text"
                      value={rulePathPattern}
                      onChange={(e) => setRulePathPattern(e.target.value)}
                      placeholder="^/api/.*"
                      className="ui-input font-mono"
                    />
                  </label>
                </div>

                <div className="space-y-1.5">
                  <span className="text-[11px] font-medium text-zinc-400">Action</span>
                  <div className="grid grid-cols-2 gap-2 sm:grid-cols-4">
                    {ACTION_OPTIONS.map((opt) => (
                      <button
                        key={opt.value}
                        type="button"
                        onClick={() => setRuleAction(opt.value)}
                        className={`rounded border px-3 py-2 text-xs font-medium transition ${
                          ruleAction === opt.value
                            ? 'border-[var(--accent)] bg-[#252826] text-white'
                            : 'border-[#2f2f2f] bg-[#141414] text-zinc-400 hover:border-[#444] hover:text-zinc-200'
                        }`}
                      >
                        {opt.label}
                      </button>
                    ))}
                  </div>
                </div>
              </div>

              {/* Conditional: BLOCK */}
              {ruleAction === 'block' && (
                <div className="ui-card space-y-3 p-4">
                  <h3 className="text-xs font-semibold text-white">Block Response</h3>
                  <div className="grid grid-cols-1 gap-3 sm:grid-cols-[140px_1fr]">
                    <label className="space-y-1">
                      <span className="text-[11px] font-medium text-zinc-400">HTTP Status</span>
                      <input
                        type="number"
                        value={ruleBlockStatus}
                        onChange={(e) => setRuleBlockStatus(Number(e.target.value))}
                        className="ui-input font-mono"
                      />
                    </label>
                    <label className="space-y-1">
                      <span className="text-[11px] font-medium text-zinc-400">Response Body</span>
                      <textarea
                        rows={4}
                        value={ruleBlockBody}
                        onChange={(e) => setRuleBlockBody(e.target.value)}
                        placeholder="Blocked by proxy rule."
                        className="ui-input font-mono"
                      />
                    </label>
                  </div>
                </div>
              )}

              {/* Conditional: REDIRECT */}
              {ruleAction === 'redirect' && (
                <div className="ui-card space-y-3 p-4">
                  <h3 className="text-xs font-semibold text-white">Redirect Target</h3>
                  <div className="grid grid-cols-1 gap-3 sm:grid-cols-[1fr_140px]">
                    <label className="space-y-1">
                      <span className="text-[11px] font-medium text-zinc-400">Redirect URL</span>
                      <input
                        type="text"
                        value={ruleRedirectUrl}
                        onChange={(e) => setRuleRedirectUrl(e.target.value)}
                        placeholder="https://target.example.com/"
                        className="ui-input font-mono"
                      />
                    </label>
                    <label className="space-y-1">
                      <span className="text-[11px] font-medium text-zinc-400">HTTP Status</span>
                      <select
                        value={ruleRedirectStatus}
                        onChange={(e) => setRuleRedirectStatus(Number(e.target.value))}
                        className="ui-input font-mono"
                      >
                        <option value={301}>301 Moved Permanently</option>
                        <option value={302}>302 Found</option>
                        <option value={307}>307 Temporary</option>
                        <option value={308}>308 Permanent</option>
                      </select>
                    </label>
                  </div>
                </div>
              )}

              {/* Conditional: INJECT JS */}
              {ruleAction === 'inject_js' && (
                <div className="ui-card space-y-4 p-4">
                  <h3 className="text-xs font-semibold text-white">JavaScript Injection</h3>

                  {jsAssets.length > 0 && (
                    <div className="space-y-1.5">
                      <span className="text-[11px] font-medium text-zinc-400">
                        Select JS Assets
                      </span>
                      <div className="flex flex-wrap gap-1.5">
                        {jsAssets.map((asset) => {
                          const active = selectedRuleSlugs.has(asset.slug);
                          return (
                            <button
                              key={asset.id}
                              type="button"
                              onClick={() => toggleRuleSlug(asset.slug)}
                              className={`rounded border px-2 py-1 font-mono text-[11px] transition ${
                                active
                                  ? 'border-[var(--accent)] bg-[var(--accent)]/15 text-white'
                                  : 'border-[#333] bg-[#141414] text-zinc-400 hover:border-[#4b4b4b] hover:text-zinc-200'
                              }`}
                            >
                              {asset.slug}
                            </button>
                          );
                        })}
                      </div>
                    </div>
                  )}

                  <label className="block space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">
                      JS Asset Slugs (comma-separated)
                    </span>
                    <input
                      type="text"
                      value={ruleInjectSlugsRaw}
                      onChange={(e) => setRuleInjectSlugsRaw(e.target.value)}
                      placeholder="helper, dark-mode"
                      className="ui-input font-mono"
                    />
                  </label>

                  <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                    <label className="space-y-1">
                      <span className="text-[11px] font-medium text-zinc-400">Inject Position</span>
                      <select
                        value={ruleInjectPosition}
                        onChange={(e) => setRuleInjectPosition(e.target.value)}
                        className="ui-input"
                      >
                        {INJECT_POSITIONS.map((pos) => (
                          <option key={pos.value} value={pos.value}>
                            {pos.label}
                          </option>
                        ))}
                      </select>
                    </label>
                    <label className="flex items-end gap-2 pb-1.5 text-xs text-zinc-200">
                      <input
                        type="checkbox"
                        checked={ruleStripCsp}
                        onChange={(e) => setRuleStripCsp(e.target.checked)}
                        className="h-4 w-4 rounded border-[#3c3c3c] bg-[#141414] accent-[var(--accent)]"
                      />
                      <span>Strip Content-Security-Policy (CSP)</span>
                    </label>
                  </div>
                </div>
              )}

              {/* Conditional: MODIFY */}
              {ruleAction === 'modify' && (
                <div className="space-y-4">
                  <div className="ui-card space-y-3 p-4">
                    <h3 className="text-xs font-semibold text-white">Path Rewrite</h3>
                    <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                      <label className="space-y-1">
                        <span className="text-[11px] font-medium text-zinc-400">
                          Rewrite Path From
                        </span>
                        <input
                          type="text"
                          value={ruleRewriteFrom}
                          onChange={(e) => setRuleRewriteFrom(e.target.value)}
                          placeholder="^/old/"
                          className="ui-input font-mono"
                        />
                      </label>
                      <label className="space-y-1">
                        <span className="text-[11px] font-medium text-zinc-400">
                          Rewrite Path To
                        </span>
                        <input
                          type="text"
                          value={ruleRewriteTo}
                          onChange={(e) => setRuleRewriteTo(e.target.value)}
                          placeholder="/new/"
                          className="ui-input font-mono"
                        />
                      </label>
                    </div>
                  </div>

                  <div className="ui-card space-y-3 p-4">
                    <div className="flex items-center justify-between">
                      <h3 className="text-xs font-semibold text-white">Headers & CSP</h3>
                      <label className="flex items-center gap-2 text-xs text-zinc-200">
                        <input
                          type="checkbox"
                          checked={ruleStripCsp}
                          onChange={(e) => setRuleStripCsp(e.target.checked)}
                          className="h-4 w-4 rounded border-[#3c3c3c] bg-[#141414] accent-[var(--accent)]"
                        />
                        <span>Strip CSP</span>
                      </label>
                    </div>

                    <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                      <label className="space-y-1">
                        <span className="text-[11px] font-medium text-zinc-400">
                          Set Request Headers (JSON)
                        </span>
                        <textarea
                          rows={4}
                          value={ruleSetReqHeaders}
                          onChange={(e) => setRuleSetReqHeaders(e.target.value)}
                          placeholder={'{\n  "X-Proxy": "mendako"\n}'}
                          className="ui-input font-mono"
                        />
                      </label>
                      <label className="space-y-1">
                        <span className="text-[11px] font-medium text-zinc-400">
                          Set Response Headers (JSON)
                        </span>
                        <textarea
                          rows={4}
                          value={ruleSetRespHeaders}
                          onChange={(e) => setRuleSetRespHeaders(e.target.value)}
                          placeholder={'{\n  "X-Frame-Options": "SAMEORIGIN"\n}'}
                          className="ui-input font-mono"
                        />
                      </label>
                    </div>

                    <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                      <label className="space-y-1">
                        <span className="text-[11px] font-medium text-zinc-400">
                          Remove Request Headers (comma-separated)
                        </span>
                        <input
                          type="text"
                          value={ruleRmReqHeaders}
                          onChange={(e) => setRuleRmReqHeaders(e.target.value)}
                          placeholder="X-Forwarded-For, Referer"
                          className="ui-input font-mono"
                        />
                      </label>
                      <label className="space-y-1">
                        <span className="text-[11px] font-medium text-zinc-400">
                          Remove Response Headers (comma-separated)
                        </span>
                        <input
                          type="text"
                          value={ruleRmRespHeaders}
                          onChange={(e) => setRuleRmRespHeaders(e.target.value)}
                          placeholder="Content-Security-Policy, X-Powered-By"
                          className="ui-input font-mono"
                        />
                      </label>
                    </div>
                  </div>

                  <div className="ui-card space-y-3 p-4">
                    <div className="flex items-center justify-between">
                      <h3 className="text-xs font-semibold text-white">Body Find & Replace</h3>
                      <label className="flex items-center gap-2 text-xs text-zinc-200">
                        <input
                          type="checkbox"
                          checked={ruleReplaceEnabled}
                          onChange={(e) => setRuleReplaceEnabled(e.target.checked)}
                          className="h-4 w-4 rounded border-[#3c3c3c] bg-[#141414] accent-[var(--accent)]"
                        />
                        <span>Enable body replacement</span>
                      </label>
                    </div>
                    {ruleReplaceEnabled && (
                      <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                        <label className="space-y-1">
                          <span className="text-[11px] font-medium text-zinc-400">Find</span>
                          <textarea
                            rows={3}
                            value={ruleReplaceFind}
                            onChange={(e) => setRuleReplaceFind(e.target.value)}
                            placeholder="Text to replace"
                            className="ui-input font-mono"
                          />
                        </label>
                        <label className="space-y-1">
                          <span className="text-[11px] font-medium text-zinc-400">
                            Replace With
                          </span>
                          <textarea
                            rows={3}
                            value={ruleReplaceWith}
                            onChange={(e) => setRuleReplaceWith(e.target.value)}
                            placeholder="Replacement text"
                            className="ui-input font-mono"
                          />
                        </label>
                      </div>
                    )}
                  </div>
                </div>
              )}
            </div>
          </div>
        </div>
      )}

      {/* TAB 2: JS ASSETS */}
      {activeTab === 'js_assets' && (
        <div className="grid min-h-0 flex-1 grid-cols-1 overflow-hidden lg:grid-cols-[320px_1fr]">
          {/* Left list */}
          <aside className="flex min-h-0 flex-col border-b border-[#2b2b2b] bg-[#181818] lg:border-b-0 lg:border-r">
            <div className="space-y-2 border-b border-[#2b2b2b] p-3">
              <div className="flex items-center justify-between">
                <span className="text-xs font-semibold text-zinc-200">JS Assets</span>
                <button type="button" onClick={resetAssetForm} className="btn-primary py-1">
                  <Plus className="h-3 w-3" aria-hidden="true" />
                  New Asset
                </button>
              </div>
              <div className="relative">
                <Search className="pointer-events-none absolute left-2.5 top-2 h-3.5 w-3.5 text-zinc-500" />
                <input
                  type="text"
                  value={assetSearch}
                  onChange={(e) => setAssetSearch(e.target.value)}
                  placeholder="Filter assets..."
                  className="ui-input pl-8"
                />
              </div>
            </div>
            <div className="min-h-0 flex-1 space-y-1 overflow-y-auto p-2">
              {filteredAssets.length === 0 ? (
                <div className="px-3 py-6 text-center text-xs text-zinc-500">
                  {jsAssets.length === 0 ? 'No JS assets yet.' : 'No matching assets.'}
                </div>
              ) : (
                filteredAssets.map((asset) => (
                  <button
                    key={asset.id}
                    type="button"
                    onClick={() => selectAsset(asset)}
                    className={`w-full rounded border px-2.5 py-2 text-left transition ${
                      selectedAssetId === asset.id
                        ? 'border-[var(--accent)] bg-[#252826]'
                        : 'border-transparent bg-[#1f1f1f] hover:border-[#3c3c3c] hover:bg-[#242424]'
                    }`}
                  >
                    <div className="flex items-center justify-between gap-2">
                      <span
                        className={`truncate font-mono text-xs font-medium ${
                          asset.enabled ? 'text-white' : 'text-zinc-500 line-through'
                        }`}
                      >
                        {asset.slug}
                      </span>
                      <span
                        className={`h-2 w-2 shrink-0 rounded-full ${
                          asset.enabled ? 'bg-emerald-400' : 'bg-zinc-600'
                        }`}
                        title={asset.enabled ? 'Enabled' : 'Disabled'}
                      />
                    </div>
                    <div className="mt-0.5 truncate text-[11px] text-zinc-400">{asset.name}</div>
                  </button>
                ))
              )}
            </div>
          </aside>

          {/* Right editor */}
          <div className="flex min-h-0 flex-1 flex-col overflow-y-auto p-4 lg:p-5">
            <div className="flex w-full flex-1 flex-col space-y-4">
              <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#2b2b2b] pb-3">
                <div>
                  <h2 className="text-sm font-semibold text-white">
                    {selectedAssetId ? `Edit JS Asset: ${assetSlug || selectedAssetId}` : 'New JS Asset'}
                  </h2>
                  <p className="text-[11px] text-zinc-400">
                    Hosted JavaScript snippets available for injection or direct loading via the proxy.
                  </p>
                </div>
                <div className="flex items-center gap-2">
                  {selectedAssetId && (
                    <TwoStepDeleteButton
                      onConfirm={handleDeleteAsset}
                      disabled={saving}
                      label="Delete"
                    />
                  )}
                  <button
                    type="button"
                    onClick={() => void handleSaveAsset()}
                    disabled={saving}
                    className="btn-primary"
                  >
                    <Save className="h-3.5 w-3.5" aria-hidden="true" />
                    {saving ? 'Saving...' : 'Save Asset'}
                  </button>
                </div>
              </div>

              <div className="ui-card space-y-3 p-4">
                <div className="grid grid-cols-1 gap-3 sm:grid-cols-[1fr_1fr_auto]">
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">Slug</span>
                    <input
                      type="text"
                      value={assetSlug}
                      onChange={(e) => setAssetSlug(e.target.value)}
                      placeholder="my-script"
                      className="ui-input font-mono"
                    />
                  </label>
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">Name</span>
                    <input
                      type="text"
                      value={assetName}
                      onChange={(e) => setAssetName(e.target.value)}
                      placeholder="My Helper Script"
                      className="ui-input"
                    />
                  </label>
                  <label className="flex items-end gap-2 pb-1.5 text-xs text-zinc-200">
                    <input
                      type="checkbox"
                      checked={assetEnabled}
                      onChange={(e) => setAssetEnabled(e.target.checked)}
                      className="h-4 w-4 rounded border-[#3c3c3c] bg-[#141414] accent-[var(--accent)]"
                    />
                    <span>Enabled</span>
                  </label>
                </div>

                <div className="rounded border border-[#262626] bg-[#121212] px-3 py-2 font-mono text-[11px] text-zinc-400">
                  <div>
                    Host URL:{' '}
                    <span className="text-sky-300">https://{previewSlug}.internal-proxy/</span>
                  </div>
                  <div>
                    Inject Path:{' '}
                    <span className="text-emerald-300">/__mendako/js/{previewSlug}.js</span>
                  </div>
                </div>

                <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">Content-Type</span>
                    <input
                      type="text"
                      value={assetContentType}
                      onChange={(e) => setAssetContentType(e.target.value)}
                      placeholder="application/javascript; charset=utf-8"
                      className="ui-input font-mono"
                    />
                  </label>
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">Cache-Control</span>
                    <input
                      type="text"
                      value={assetCacheControl}
                      onChange={(e) => setAssetCacheControl(e.target.value)}
                      placeholder="public, max-age=300"
                      className="ui-input font-mono"
                    />
                  </label>
                </div>
              </div>

              <div className="ui-card flex min-h-[320px] flex-1 flex-col p-4">
                <div className="mb-2 flex items-center justify-between">
                  <span className="text-[11px] font-medium text-zinc-400">JavaScript Content</span>
                  <span className="font-mono text-[10px] text-zinc-500">
                    {assetContent.split(/\r?\n/).length} lines · {assetContent.length} bytes
                  </span>
                </div>
                <div className="min-h-[520px] flex-1 overflow-hidden rounded border border-[#2f2f2f] bg-[#1e1e1e]">
                  <Editor
                    height="calc(100vh - 340px)"
                    language="javascript"
                    theme="vs-dark"
                    value={assetContent}
                    onChange={(value) => setAssetContent(value ?? '')}
                    options={CODE_EDITOR_OPTIONS}
                  />
                </div>
              </div>
            </div>
          </div>
        </div>
      )}

      {/* TAB 3: ROTO SCRIPTS */}
      {activeTab === 'roto_scripts' && (
        <div className="grid min-h-0 flex-1 grid-cols-1 overflow-hidden lg:grid-cols-[320px_1fr]">
          {/* Left list */}
          <aside className="flex min-h-0 flex-col border-b border-[#2b2b2b] bg-[#181818] lg:border-b-0 lg:border-r">
            <div className="space-y-2 border-b border-[#2b2b2b] p-3">
              <div className="flex items-center justify-between">
                <span className="text-xs font-semibold text-zinc-200">Roto Scripts</span>
                <button type="button" onClick={resetScriptForm} className="btn-primary py-1">
                  <Plus className="h-3 w-3" aria-hidden="true" />
                  New Script
                </button>
              </div>
              <div className="relative">
                <Search className="pointer-events-none absolute left-2.5 top-2 h-3.5 w-3.5 text-zinc-500" />
                <input
                  type="text"
                  value={scriptSearch}
                  onChange={(e) => setScriptSearch(e.target.value)}
                  placeholder="Filter scripts..."
                  className="ui-input pl-8"
                />
              </div>
            </div>
            <div className="min-h-0 flex-1 space-y-1 overflow-y-auto p-2">
              {filteredScripts.length === 0 ? (
                <div className="px-3 py-6 text-center text-xs text-zinc-500">
                  {rotoScripts.length === 0 ? 'No Roto scripts yet.' : 'No matching scripts.'}
                </div>
              ) : (
                filteredScripts.map((script) => {
                  const rowError = getScriptCompileError(script);
                  return (
                    <button
                      key={script.id}
                      type="button"
                      onClick={() => selectScript(script)}
                      className={`w-full rounded border px-2.5 py-2 text-left transition ${
                        selectedScriptId === script.id
                          ? 'border-[var(--accent)] bg-[#252826]'
                          : 'border-transparent bg-[#1f1f1f] hover:border-[#3c3c3c] hover:bg-[#242424]'
                      }`}
                    >
                      <div className="flex items-center justify-between gap-2">
                        <span
                          className={`truncate text-xs font-medium ${
                            script.enabled ? 'text-white' : 'text-zinc-500 line-through'
                          }`}
                        >
                          {script.name}
                        </span>
                        <div className="flex shrink-0 items-center gap-1.5">
                          {rowError && (
                            <AlertCircle
                              className="h-3.5 w-3.5 text-red-400"
                              aria-label="Compile error"
                            />
                          )}
                          <span className="rounded border border-[#333] bg-[#141414] px-1.5 py-0.5 font-mono text-[10px] text-zinc-400">
                            #{script.priority}
                          </span>
                        </div>
                      </div>
                      <div className="mt-0.5 truncate font-mono text-[10px] text-zinc-400">
                        {script.hostPattern}
                        {script.pathPattern ? ` ${script.pathPattern}` : ''}
                      </div>
                      {rowError && (
                        <div className="mt-1 truncate rounded border border-red-800/50 bg-red-950/40 px-1.5 py-0.5 font-mono text-[10px] text-red-300">
                          {rowError}
                        </div>
                      )}
                    </button>
                  );
                })
              )}
            </div>
          </aside>

          {/* Right editor */}
          <div className="flex min-h-0 flex-1 flex-col overflow-y-auto p-4 lg:p-5">
            <div className="flex w-full flex-1 flex-col space-y-4">
              <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#2b2b2b] pb-3">
                <div>
                  <h2 className="text-sm font-semibold text-white">
                    {selectedScriptId
                      ? `Edit Roto Script: ${scriptName || selectedScriptId}`
                      : 'New Roto Script'}
                  </h2>
                  <p className="text-[11px] text-zinc-400">
                    Custom Roto scripts executed in the proxy edge pipeline for matching hosts and paths.
                  </p>
                </div>
                <div className="flex items-center gap-2">
                  {selectedScriptId && (
                    <TwoStepDeleteButton
                      onConfirm={handleDeleteScript}
                      disabled={saving}
                      label="Delete"
                    />
                  )}
                  <button
                    type="button"
                    onClick={() => void handleSaveScript()}
                    disabled={saving}
                    className="btn-primary"
                  >
                    <Save className="h-3.5 w-3.5" aria-hidden="true" />
                    {saving ? 'Saving...' : 'Save Script'}
                  </button>
                </div>
              </div>

              {activeScriptCompileError && (
                <div className="flex items-start gap-2 rounded border border-red-700/60 bg-red-950/35 px-3.5 py-2.5 text-xs text-red-200">
                  <AlertCircle className="mt-0.5 h-4 w-4 shrink-0 text-red-400" aria-hidden="true" />
                  <div className="min-w-0 space-y-1">
                    <div className="font-semibold text-red-300">Cranelift JIT Compile Error</div>
                    <pre className="whitespace-pre-wrap break-words font-mono text-[11px] text-red-200">
                      {activeScriptCompileError}
                    </pre>
                  </div>
                </div>
              )}

              <div className="ui-card space-y-3 p-4">
                <div className="grid grid-cols-1 gap-3 sm:grid-cols-[1fr_110px_auto]">
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">Name</span>
                    <input
                      type="text"
                      value={scriptName}
                      onChange={(e) => setScriptName(e.target.value)}
                      placeholder="e.g. Rewrite response headers"
                      className="ui-input"
                    />
                  </label>
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">Priority</span>
                    <input
                      type="number"
                      value={scriptPriority}
                      onChange={(e) => setScriptPriority(Number(e.target.value))}
                      className="ui-input font-mono"
                    />
                  </label>
                  <label className="flex items-end gap-2 pb-1.5 text-xs text-zinc-200">
                    <input
                      type="checkbox"
                      checked={scriptEnabled}
                      onChange={(e) => setScriptEnabled(e.target.checked)}
                      className="h-4 w-4 rounded border-[#3c3c3c] bg-[#141414] accent-[var(--accent)]"
                    />
                    <span>Enabled</span>
                  </label>
                </div>

                <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">
                      Host Pattern (regex)
                    </span>
                    <input
                      type="text"
                      value={scriptHostPattern}
                      onChange={(e) => setScriptHostPattern(e.target.value)}
                      placeholder=".*"
                      className="ui-input font-mono"
                    />
                  </label>
                  <label className="space-y-1">
                    <span className="text-[11px] font-medium text-zinc-400">
                      Path Pattern (regex, optional)
                    </span>
                    <input
                      type="text"
                      value={scriptPathPattern}
                      onChange={(e) => setScriptPathPattern(e.target.value)}
                      placeholder="^/api/.*"
                      className="ui-input font-mono"
                    />
                  </label>
                </div>
              </div>

              <div className="ui-card flex min-h-[340px] flex-1 flex-col p-4">
                <div className="mb-2 flex items-center justify-between">
                  <span className="text-[11px] font-medium text-zinc-400">Roto Source</span>
                  <span className="font-mono text-[10px] text-zinc-500">
                    {scriptSource.split(/\r?\n/).length} lines · {scriptSource.length} bytes
                  </span>
                </div>
                <div className="min-h-[520px] flex-1 overflow-hidden rounded border border-[#2f2f2f] bg-[#1e1e1e]">
                  <Editor
                    height="calc(100vh - 340px)"
                    language="roto"
                    theme="vs-dark"
                    beforeMount={registerRotoLanguage}
                    value={scriptSource}
                    onChange={(value) => setScriptSource(value ?? '')}
                    options={CODE_EDITOR_OPTIONS}
                  />
                </div>
              </div>
            </div>
          </div>
        </div>
      )}
      {/* TAB 4: LIVE CONNECTIONS */}
      {activeTab === 'connections' && (
        <div className="flex min-h-0 flex-1 flex-col overflow-hidden p-4 lg:p-6">
          <div className="mx-auto flex min-h-0 w-full max-w-6xl flex-1 flex-col space-y-3">
            <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#2b2b2b] pb-3">
              <div>
                <h2 className="text-sm font-semibold text-white">Live Connections</h2>
                <p className="text-[11px] text-zinc-400">
                  Active TCP/UDP/QUIC proxy sessions reported by the Rust ingress engine.
                </p>
              </div>
              <div className="flex items-center gap-3">
                <label className="flex items-center gap-1.5 text-xs text-zinc-300">
                  <input
                    type="checkbox"
                    checked={autoRefreshConns}
                    onChange={(e) => setAutoRefreshConns(e.target.checked)}
                    className="h-3.5 w-3.5 rounded border-[#3c3c3c] bg-[#141414] accent-[var(--accent)]"
                  />
                  <span>Auto-refresh (2s)</span>
                </label>
                <button
                  type="button"
                  onClick={() => void loadConnections()}
                  disabled={connectionsLoading}
                  className="btn-secondary"
                >
                  <RefreshCw
                    className={`h-3 w-3 ${connectionsLoading ? 'animate-spin' : ''}`}
                    aria-hidden="true"
                  />
                  Refresh
                </button>
              </div>
            </div>

            <div className="mb-3 grid gap-2 rounded border border-[#2b2b2b] bg-[#141414] p-3 sm:grid-cols-4">
              <label className="text-[10px] uppercase tracking-wider text-zinc-400">
                Bandwidth (kbps)
                <input
                  type="number"
                  min={0}
                  value={throttleBwKbps}
                  onChange={(e) => setThrottleBwKbps(Number(e.target.value) || 0)}
                  className="ui-input mt-1 font-mono text-xs"
                />
              </label>
              <label className="text-[10px] uppercase tracking-wider text-zinc-400">
                Latency (ms)
                <input
                  type="number"
                  min={0}
                  value={throttleLatencyMs}
                  onChange={(e) => setThrottleLatencyMs(Number(e.target.value) || 0)}
                  className="ui-input mt-1 font-mono text-xs"
                />
              </label>
              <label className="text-[10px] uppercase tracking-wider text-zinc-400">
                Jitter (±ms)
                <input
                  type="number"
                  min={0}
                  value={throttleJitterMs}
                  onChange={(e) => setThrottleJitterMs(Number(e.target.value) || 0)}
                  className="ui-input mt-1 font-mono text-xs"
                />
              </label>
              <label className="text-[10px] uppercase tracking-wider text-zinc-400">
                Stall After (bytes)
                <input
                  type="number"
                  min={0}
                  value={throttleStallBytes}
                  onChange={(e) => setThrottleStallBytes(Number(e.target.value) || 0)}
                  className="ui-input mt-1 font-mono text-xs"
                />
              </label>
            </div>

            <div className="ui-card min-h-0 flex-1 overflow-auto">
              {connections.length === 0 ? (
                <div className="px-4 py-12 text-center text-xs text-zinc-500">
                  {connectionsLoading ? 'Loading active connections...' : 'No active connections.'}
                </div>
              ) : (
                <table className="w-full border-collapse text-left text-xs">
                  <thead className="sticky top-0 border-b border-[#2b2b2b] bg-[#181818] text-[11px] font-medium text-zinc-400">
                    <tr>
                      <th className="px-3 py-2">ID</th>
                      <th className="px-3 py-2">Protocol</th>
                      <th className="px-3 py-2">Client</th>
                      <th className="px-3 py-2">Server Name</th>
                      <th className="px-3 py-2">Rule</th>
                      <th className="px-3 py-2">Target</th>
                      <th className="px-3 py-2">TX / RX</th>
                      <th className="px-3 py-2">Duration</th>
                      <th className="px-3 py-2 text-right">Action</th>
                    </tr>
                  </thead>
                  <tbody className="divide-y divide-[#252525]">
                    {connections.map((conn) => (
                      <tr key={conn.id} className="hover:bg-[#232323]">
                        <td className="whitespace-nowrap px-3 py-2 font-mono text-zinc-400">
                          {conn.id}
                        </td>
                        <td className="whitespace-nowrap px-3 py-2">
                          <span className="rounded border border-[#333] bg-[#141414] px-1.5 py-0.5 font-mono text-[10px] uppercase text-zinc-300">
                            {conn.protocol}
                          </span>
                        </td>
                        <td className="whitespace-nowrap px-3 py-2 font-mono text-zinc-200">
                          {conn.client}
                        </td>
                        <td className="max-w-[200px] truncate px-3 py-2 font-mono text-sky-300">
                          {conn.server_name || '—'}
                        </td>
                        <td className="max-w-[160px] truncate px-3 py-2 text-zinc-300">
                          {conn.rule}
                        </td>
                        <td className="max-w-[200px] truncate px-3 py-2 font-mono text-zinc-300">
                          {conn.target}
                        </td>
                        <td className="whitespace-nowrap px-3 py-2 font-mono text-[11px] text-zinc-300">
                          <span className="text-emerald-300">{formatBytes(conn.bytes_tx)}</span>
                          {' / '}
                          <span className="text-sky-300">{formatBytes(conn.bytes_rx)}</span>
                        </td>
                        <td className="whitespace-nowrap px-3 py-2 font-mono text-zinc-400">
                          {formatDuration(conn.duration_ms)}
                        </td>
                        <td className="whitespace-nowrap px-3 py-2 text-right">
                          <div className="inline-flex items-center gap-1.5">
                            <button
                              type="button"
                              onClick={() => void handleToggleThrottle(conn)}
                              className={`inline-flex items-center gap-1 rounded border px-2 py-1 text-[11px] font-medium transition ${
                                conn.throttled
                                  ? 'border-amber-600/70 bg-amber-950/50 text-amber-300 hover:bg-amber-900/50'
                                  : 'border-[#333] bg-[#1a1a1a] text-zinc-300 hover:bg-[#252525]'
                              }`}
                            >
                              {conn.throttled ? 'Unthrottle' : 'Throttle'}
                            </button>
                            <button
                              type="button"
                              onClick={() => void handleKillConnection(conn.id)}
                              disabled={killingConnId === conn.id}
                              className="inline-flex items-center gap-1 rounded border border-red-800/60 bg-red-950/40 px-2 py-1 text-[11px] font-medium text-red-300 transition hover:bg-red-900/50 hover:text-red-200 disabled:opacity-50"
                            >
                              <Ban className="h-3 w-3" aria-hidden="true" />
                              {killingConnId === conn.id ? 'Killing...' : 'Kill'}
                            </button>
                          </div>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
