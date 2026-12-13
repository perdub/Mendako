import { useCallback, useEffect, useRef, useState } from 'react';
import Editor, { type Monaco } from '@monaco-editor/react';
import {
  CheckCircle2,
  Code2,
  FileCode2,
  History,
  Play,
  Plus,
  Power,
  RotateCcw,
  Save,
  Terminal,
  Trash2,
  X,
} from 'lucide-react';
import {
  api,
  type PublishScriptResponse,
  type ScriptSourceDetails,
  type ScriptSourceSummary,
  type ScriptVersionDto,
} from '../api/client';
import {
  registerCSharpLanguageProviders,
  ScriptLanguageWsClient,
  type LanguageWsStatus,
  type MonacoDisposable,
  type MonacoStandaloneEditor,
  type ScriptDefinitionDto,
  type ScriptDiagnosticDto,
} from '../api/scriptLanguageClient';

const DEFAULT_SCRIPT_TEMPLATE = `public class DomainFilterScript : DnsScript
{
    [Property(Name = "Blocked Suffix", Description = "Domain suffix to block with NXDOMAIN")]
    public string BlockedSuffix { get; set; } = ".ads.example";

    public override async ValueTask Process(DnsContext dnsContext)
    {
        var question = dnsContext.Request.Questions.FirstOrDefault();
        if (question is not null && question.Name.ToString().EndsWith(BlockedSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var response = dnsContext.Request.CreateResponseInstance();
            response.ReturnCode = ReturnCode.NxDomain;
            dnsContext.Response = response;
            return;
        }

        if (Next is not null)
        {
            await Next.Process(dnsContext).ConfigureAwait(false);
        }
    }
}`;

interface ScriptsPageProps {
  scripts: string[];
  onCompiled: () => Promise<void>;
}

export function ScriptsPage({ scripts, onCompiled }: ScriptsPageProps) {
  const [sources, setSources] = useState<ScriptSourceSummary[]>([]);
  const [activeSource, setActiveSource] = useState<ScriptSourceDetails | null>(null);
  const [code, setCode] = useState(DEFAULT_SCRIPT_TEMPLATE);
  const [draftDirty, setDraftDirty] = useState(false);

  const [newScriptName, setNewScriptName] = useState('');
  const [creating, setCreating] = useState(false);
  const [showCreateForm, setShowCreateForm] = useState(false);

  const [savingDraft, setSavingDraft] = useState(false);
  const [publishing, setPublishing] = useState(false);
  const [publishNote, setPublishNote] = useState('');
  const [outputStatus, setOutputStatus] = useState<{ ok: boolean; text: string } | null>(null);
  const [publishResult, setPublishResult] = useState<PublishScriptResponse | null>(null);

  const [historyOpen, setHistoryOpen] = useState(false);
  const [rollingBackId, setRollingBackId] = useState<string | null>(null);
  const [diagnostics, setDiagnostics] = useState<ScriptDiagnosticDto[]>([]);
  const [wsStatus, setWsStatus] = useState<LanguageWsStatus>('connecting');
  const [monacoReady, setMonacoReady] = useState<Monaco | null>(null);
  const [metadataPreview, setMetadataPreview] = useState<ScriptDefinitionDto | null>(null);

  const editorRef = useRef<MonacoStandaloneEditor | null>(null);
  const monacoRef = useRef<Monaco | null>(null);
  const wsClientRef = useRef<ScriptLanguageWsClient | null>(null);

  const applyDiagnosticsToEditor = useCallback((items: ScriptDiagnosticDto[]) => {
    setDiagnostics(items);
    const monaco = monacoRef.current;
    const model = editorRef.current?.getModel();
    if (!monaco || !model) return;

    const markers = items.map((d) => ({
      startLineNumber: d.startLine,
      startColumn: d.startColumn,
      endLineNumber: d.endLine,
      endColumn: Math.max(d.endColumn, d.startColumn + 1),
      message: `${d.code}: ${d.message}`,
      code: d.code,
      severity:
        d.severity === 'error'
          ? monaco.MarkerSeverity.Error
          : d.severity === 'warning'
            ? monaco.MarkerSeverity.Warning
            : monaco.MarkerSeverity.Info,
    }));
    monaco.editor.setModelMarkers(model, 'roslyn', markers);
  }, []);

  const loadSources = useCallback(async (selectId?: string) => {
    const list = await api.getScriptSources();
    setSources(list);

    const targetId = selectId ?? (list[0]?.id || undefined);
    if (targetId) {
      const details = await api.getScriptSource(targetId);
      setActiveSource(details);
      setCode(details.draftCode || DEFAULT_SCRIPT_TEMPLATE);
      setDraftDirty(false);
    } else {
      setActiveSource(null);
      setCode(DEFAULT_SCRIPT_TEMPLATE);
      setDraftDirty(false);
    }
  }, []);

  useEffect(() => {
    void loadSources();
  }, [loadSources]);

  useEffect(() => {
    const client = new ScriptLanguageWsClient(applyDiagnosticsToEditor, setWsStatus);
    wsClientRef.current = client;

    let disposables: MonacoDisposable[] = [];
    if (monacoReady) {
      disposables = registerCSharpLanguageProviders(
        monacoReady,
        client,
        (def) => setMetadataPreview(def),
      );
      void client.syncDiagnostics(editorRef.current?.getValue() ?? code).catch(() => {});
    }

    return () => {
      for (const d of disposables) {
        d.dispose();
      }
      client.dispose();
      wsClientRef.current = null;
    };
  }, [applyDiagnosticsToEditor, monacoReady]);

  useEffect(() => {
    const client = wsClientRef.current;
    if (!client) return;

    const timer = window.setTimeout(() => {
      void client.syncDiagnostics(code).catch(() => {
        // Ignore transient WS errors while reconnecting
      });
    }, 300);

    return () => window.clearTimeout(timer);
  }, [code, activeSource?.id, monacoReady]);

  const handleEditorMount = (
    editor: MonacoStandaloneEditor,
    monaco: Monaco,
  ) => {
    editorRef.current = editor;
    monacoRef.current = monaco;
    setMonacoReady(monaco);
  };

  const handleSelectSource = async (id: string) => {
    if (activeSource?.id === id) return;
    setOutputStatus(null);
    setPublishResult(null);
    try {
      const details = await api.getScriptSource(id);
      setActiveSource(details);
      setCode(details.draftCode);
      setDraftDirty(false);
    } catch (err) {
      setOutputStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to load script.',
      });
    }
  };

  const handleCreateSource = async () => {
    const trimmed = newScriptName.trim();
    if (!trimmed) return;
    const normalized = trimmed.endsWith('.cs') ? trimmed : `${trimmed}.cs`;
    setCreating(true);
    setOutputStatus(null);
    try {
      const created = await api.createScriptSource({
        scriptName: normalized,
        sourceCode: DEFAULT_SCRIPT_TEMPLATE,
      });
      setNewScriptName('');
      setShowCreateForm(false);
      await loadSources(created.id);
      setOutputStatus({ ok: true, text: `Created draft '${created.scriptName}'.` });
    } catch (err) {
      setOutputStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to create script.',
      });
    } finally {
      setCreating(false);
    }
  };

  const handleSaveDraft = async () => {
    if (!activeSource) return;
    setSavingDraft(true);
    setOutputStatus(null);
    try {
      const updated = await api.updateScriptDraft(activeSource.id, { draftCode: code });
      setActiveSource(updated);
      setDraftDirty(false);
      await loadSources(updated.id);
      setOutputStatus({ ok: true, text: `Draft saved for '${updated.scriptName}'.` });
    } catch (err) {
      setOutputStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save draft.',
      });
    } finally {
      setSavingDraft(false);
    }
  };

  const handlePublish = async () => {
    setPublishing(true);
    setOutputStatus(null);
    setPublishResult(null);
    try {
      let targetId = activeSource?.id;
      if (!targetId) {
        const fallbackName = `CustomScript_${Date.now()}.cs`;
        const created = await api.createScriptSource({
          scriptName: fallbackName,
          sourceCode: code,
        });
        targetId = created.id;
      }

      const res = await api.publishScript(targetId, {
        code,
        note: publishNote.trim() || undefined,
      });
      setPublishResult(res);
      if (res.success) {
        setPublishNote('');
        setDraftDirty(false);
        setOutputStatus({
          ok: true,
          text: `Published v${res.version?.versionNumber ?? '?'} (${res.fromCache ? 'cache' : 'compiled'}): ${res.compiledTypes?.join(', ') || 'no DnsScript types found'}.`,
        });
        await loadSources(targetId);
        await onCompiled();
      } else {
        setOutputStatus({ ok: false, text: res.error ?? 'Compilation failed.' });
        await loadSources(targetId);
      }
    } catch (err) {
      setOutputStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Publish request failed.',
      });
    } finally {
      setPublishing(false);
    }
  };

  const handleRollback = async (version: ScriptVersionDto) => {
    if (!activeSource) return;
    setRollingBackId(version.id);
    setOutputStatus(null);
    try {
      const res = await api.rollbackScriptVersion(activeSource.id, version.id);
      setPublishResult(res);
      if (res.success) {
        setCode(version.sourceCode);
        setDraftDirty(false);
        setOutputStatus({
          ok: true,
          text: `Rolled back '${activeSource.scriptName}' to v${version.versionNumber} (${res.fromCache ? 'cache' : 'compiled'}).`,
        });
        await loadSources(activeSource.id);
        await onCompiled();
      } else {
        setOutputStatus({ ok: false, text: res.error ?? 'Rollback failed.' });
      }
    } catch (err) {
      setOutputStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Rollback request failed.',
      });
    } finally {
      setRollingBackId(null);
    }
  };

  const handleToggleEnabled = async () => {
    if (!activeSource) return;
    setOutputStatus(null);
    try {
      const updated = activeSource.enabled
        ? await api.unloadScriptSource(activeSource.id)
        : await api.updateScriptDraft(activeSource.id, { enabled: true });
      setActiveSource(updated);
      await loadSources(updated.id);
      await onCompiled();
      setOutputStatus({
        ok: true,
        text: updated.enabled
          ? `Enabled and loaded '${updated.scriptName}'.`
          : `Unloaded and disabled '${updated.scriptName}'.`,
      });
    } catch (err) {
      setOutputStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to toggle script state.',
      });
    }
  };

  const handleDeleteSource = async () => {
    if (!activeSource) return;
    const deletedName = activeSource.scriptName;
    try {
      await api.deleteScriptSource(activeSource.id);
      setPublishResult(null);
      await loadSources();
      await onCompiled();
      setOutputStatus({ ok: true, text: `Deleted script '${deletedName}' and reloaded graph.` });
    } catch (err) {
      setOutputStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete script.',
      });
    }
  };

  const errorCount = diagnostics.filter((d) => d.severity === 'error').length;

  return (
    <div className="flex min-h-0 flex-1 bg-[#1e1e1e]">
      {/* Left Sidebar: Saved Scripts + Loaded Types */}
      <div className="hidden w-64 shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] md:flex">
        <div className="flex items-center justify-between border-b border-[#2b2b2b] px-3 py-2">
          <span className="text-xs font-medium text-zinc-400">Script Sources</span>
          <button
            type="button"
            onClick={() => setShowCreateForm((prev) => !prev)}
            title="New script"
            className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
          >
            <Plus className="h-3.5 w-3.5" />
          </button>
        </div>

        {showCreateForm && (
          <div className="border-b border-[#2b2b2b] p-2">
            <input
              type="text"
              value={newScriptName}
              onChange={(e) => setNewScriptName(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === 'Enter') void handleCreateSource();
              }}
              placeholder="MyFilter.cs"
              className="w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
            />
            <div className="mt-1.5 flex justify-end gap-1.5">
              <button
                type="button"
                onClick={() => setShowCreateForm(false)}
                className="rounded px-2 py-0.5 text-[11px] text-zinc-400 hover:text-white"
              >
                Cancel
              </button>
              <button
                type="button"
                disabled={creating || !newScriptName.trim()}
                onClick={() => void handleCreateSource()}
                className="rounded bg-[var(--accent)] px-2.5 py-0.5 text-[11px] font-medium text-[var(--accent-fg)] disabled:opacity-50"
              >
                Create
              </button>
            </div>
          </div>
        )}

        <div className="flex-1 overflow-y-auto py-1">
          {sources.length === 0 ? (
            <div className="px-3 py-2 text-[11px] text-zinc-500">
              No saved scripts yet. Click + to create or click Publish &amp; Build directly.
            </div>
          ) : (
            sources.map((src) => {
              const selected = activeSource?.id === src.id;
              return (
                <button
                  key={src.id}
                  type="button"
                  onClick={() => void handleSelectSource(src.id)}
                  className={`flex w-full items-center justify-between gap-2 px-3 py-1.5 text-left text-xs ${
                    selected
                      ? 'bg-[#2a2d2e] text-white'
                      : 'text-zinc-400 hover:bg-[#232627] hover:text-zinc-200'
                  }`}
                >
                  <span className="flex min-w-0 items-center gap-2">
                    <FileCode2
                      className={`h-3.5 w-3.5 shrink-0 ${
                        src.lastCompileError
                          ? 'text-red-400'
                          : src.enabled
                            ? 'text-zinc-300'
                            : 'text-zinc-600'
                      }`}
                    />
                    <span className="truncate">{src.scriptName}</span>
                  </span>
                  <span className="flex shrink-0 items-center gap-1 text-[10px]">
                    {src.hasDraftChanges && (
                      <span title="Unpublished draft changes" className="text-amber-400">
                        ●
                      </span>
                    )}
                    {src.activeVersionNumber ? (
                      <span className="rounded bg-[#1e1e1e] px-1 text-zinc-400">
                        v{src.activeVersionNumber}
                      </span>
                    ) : (
                      <span className="text-zinc-500">draft</span>
                    )}
                  </span>
                </button>
              );
            })
          )}

          <div className="mt-4 px-3 pb-1 text-[11px] font-medium text-zinc-500">
            Loaded DNS Types ({scripts.length})
          </div>

          {scripts.map((script) => (
            <div
              key={script}
              title={script}
              className="flex items-center gap-2 px-3 py-1.5 text-xs text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
            >
              <Code2 className="h-3.5 w-3.5 shrink-0 text-zinc-500" />
              <span className="truncate">{script.split('.').pop()}</span>
            </div>
          ))}
        </div>
      </div>

      {/* Main Editor Area */}
      <div className="flex min-w-0 flex-1 flex-col">
        <div className="flex h-10 shrink-0 items-center justify-between border-b border-[#2b2b2b] bg-[#181818] pr-3">
          <div className="flex h-full min-w-0 items-center">
            <div className="flex h-full items-center border-r border-[#2b2b2b] border-t-2 border-t-[var(--accent)] bg-[#1e1e1e] px-3 text-xs text-white">
              <FileCode2 className="mr-2 h-3.5 w-3.5 text-zinc-400" />
              <span className="truncate">{activeSource?.scriptName ?? 'ScratchScript.cs'}</span>
              {draftDirty && <span className="ml-1.5 text-amber-400">*</span>}
            </div>
            {activeSource?.activeVersionNumber && (
              <span className="ml-3 hidden text-[11px] text-zinc-400 sm:inline">
                Active: v{activeSource.activeVersionNumber}
                {!activeSource.enabled ? ' (unloaded)' : ''}
              </span>
            )}
          </div>

          <div className="flex items-center gap-1.5">
            {activeSource && (
              <>
                <button
                  type="button"
                  onClick={() => void handleSaveDraft()}
                  disabled={savingDraft}
                  className="inline-flex items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1 text-xs text-zinc-200 transition hover:border-zinc-500 disabled:opacity-50"
                >
                  <Save className="h-3 w-3" />
                  {savingDraft ? 'Saving...' : 'Save Draft'}
                </button>

                <button
                  type="button"
                  onClick={() => setHistoryOpen((prev) => !prev)}
                  className={`inline-flex items-center gap-1 rounded border px-2.5 py-1 text-xs transition ${
                    historyOpen
                      ? 'border-[var(--accent)] bg-[#252526] text-white'
                      : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-200 hover:border-zinc-500'
                  }`}
                >
                  <History className="h-3 w-3" />
                  Versions ({activeSource.versions.length})
                </button>

                <button
                  type="button"
                  onClick={() => void handleToggleEnabled()}
                  title={activeSource.enabled ? 'Unload & Disable' : 'Enable & Load'}
                  className="inline-flex items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-xs text-zinc-300 hover:border-zinc-500"
                >
                  <Power className={`h-3 w-3 ${activeSource.enabled ? 'text-emerald-400' : 'text-zinc-500'}`} />
                  {activeSource.enabled ? 'Loaded' : 'Unloaded'}
                </button>

                <button
                  type="button"
                  onClick={() => void handleDeleteSource()}
                  title="Delete script"
                  className="rounded border border-[#3c3c3c] bg-[#1e1e1e] p-1.5 text-zinc-400 hover:border-red-500/50 hover:text-red-400"
                >
                  <Trash2 className="h-3 w-3" />
                </button>
              </>
            )}

            <input
              type="text"
              value={publishNote}
              onChange={(e) => setPublishNote(e.target.value)}
              placeholder="Version note (optional)"
              className="hidden w-36 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-xs text-zinc-200 focus:border-[var(--accent)] focus:outline-none lg:block"
            />

            <button
              type="button"
              onClick={() => void handlePublish()}
              disabled={publishing}
              className="inline-flex items-center gap-1.5 rounded bg-[var(--accent)] px-3 py-1 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
            >
              <Play className="h-3 w-3" />
              {publishing ? 'Building...' : 'Publish & Build'}
            </button>
          </div>
        </div>

        <div className="flex min-h-0 flex-1">
          <div className="min-w-0 flex-1 bg-[#1e1e1e]">
            <Editor
              height="100%"
              defaultLanguage="csharp"
              theme="vs-dark"
              value={code}
              onMount={handleEditorMount}
              onChange={(value) => {
                setCode(value ?? '');
                setDraftDirty(true);
              }}
              options={{
                fontSize: 13,
                fontFamily: '"JetBrains Mono", Consolas, "Courier New", monospace',
                minimap: { enabled: false },
                scrollBeyondLastLine: false,
                automaticLayout: true,
                tabSize: 4,
                padding: { top: 12 },
                quickSuggestions: { other: true, comments: false, strings: false },
                suggestOnTriggerCharacters: true,
                wordBasedSuggestions: 'off',
              }}
            />
          </div>

          {historyOpen && activeSource && (
            <aside className="flex w-72 shrink-0 flex-col border-l border-[#2b2b2b] bg-[#181818]">
              <div className="flex items-center justify-between border-b border-[#2b2b2b] px-3 py-2">
                <span className="text-xs font-medium text-white">Version History</span>
                <button
                  type="button"
                  onClick={() => setHistoryOpen(false)}
                  className="rounded p-0.5 text-zinc-400 hover:text-white"
                >
                  <X className="h-3.5 w-3.5" />
                </button>
              </div>
              <div className="flex-1 space-y-2 overflow-y-auto p-3">
                {activeSource.versions.length === 0 ? (
                  <div className="text-xs text-zinc-500">
                    No published versions yet. Click Publish &amp; Build to create v1.
                  </div>
                ) : (
                  activeSource.versions.map((ver) => {
                    const isActive = activeSource.activeVersionId === ver.id;
                    return (
                      <div
                        key={ver.id}
                        className={`rounded border p-2.5 text-xs ${
                          isActive
                            ? 'border-[var(--accent)] bg-[#1e1e1e]'
                            : 'border-[#2b2b2b] bg-[#1e1e1e]'
                        }`}
                      >
                        <div className="flex items-center justify-between">
                          <span className="font-medium text-white">v{ver.versionNumber}</span>
                          {isActive && (
                            <span className="inline-flex items-center gap-1 text-[10px] text-[var(--accent)]">
                              <CheckCircle2 className="h-3 w-3" />
                              Active
                            </span>
                          )}
                        </div>
                        <div className="mt-1 font-mono text-[10px] text-zinc-500">
                          {ver.contentHash.slice(0, 12)} ·{' '}
                          {new Date(ver.createdAtUtc).toLocaleString()}
                        </div>
                        {ver.note && (
                          <div className="mt-1 text-[11px] text-zinc-300">{ver.note}</div>
                        )}
                        <div className="mt-2 flex gap-2">
                          <button
                            type="button"
                            onClick={() => {
                              setCode(ver.sourceCode);
                              setDraftDirty(true);
                            }}
                            className="rounded border border-[#3c3c3c] px-2 py-0.5 text-[11px] text-zinc-300 hover:border-zinc-500"
                          >
                            Load Draft
                          </button>
                          {!isActive && (
                            <button
                              type="button"
                              disabled={rollingBackId === ver.id}
                              onClick={() => void handleRollback(ver)}
                              className="inline-flex items-center gap-1 rounded bg-[var(--accent)] px-2 py-0.5 text-[11px] font-medium text-[var(--accent-fg)] disabled:opacity-50"
                            >
                              <RotateCcw className="h-3 w-3" />
                              {rollingBackId === ver.id ? 'Switching...' : 'Rollback'}
                            </button>
                          )}
                        </div>
                      </div>
                    );
                  })
                )}
              </div>
            </aside>
          )}
        </div>

        {/* Output + Live Roslyn Diagnostics */}
        <div className="h-40 shrink-0 overflow-y-auto border-t border-[#2b2b2b] bg-[#181818] p-3">
          <div className="mb-2 flex items-center justify-between text-xs font-medium text-zinc-400">
            <span className="flex items-center gap-2">
              <Terminal className="h-3.5 w-3.5" />
              Output &amp; Diagnostics
            </span>
            <span className="text-[11px] text-zinc-500">
              WS: {wsStatus} · Roslyn: {errorCount} error(s), {diagnostics.length - errorCount} warning/info
            </span>
          </div>

          {outputStatus && (
            <pre
              className={`mb-2 whitespace-pre-wrap break-words font-mono text-xs ${
                outputStatus.ok ? 'text-emerald-300' : 'text-red-400'
              }`}
            >
              {outputStatus.text}
            </pre>
          )}

          {publishResult?.success && publishResult.compiledTypes && (
            <div className="mb-2 font-mono text-xs text-zinc-300">
              Types loaded: {publishResult.compiledTypes.join(', ') || 'None'}
            </div>
          )}

          {diagnostics.length === 0 ? (
            !outputStatus && (
              <div className="text-xs text-zinc-500">
                No Roslyn diagnostics. Save drafts safely or click Publish &amp; Build to compile &amp; reload graph.
              </div>
            )
          ) : (
            <div className="space-y-1 font-mono text-xs">
              {diagnostics.map((d, idx) => (
                <button
                  key={`${d.code}-${d.startLine}-${d.startColumn}-${idx}`}
                  type="button"
                  onClick={() => {
                    editorRef.current?.revealLineInCenter(d.startLine);
                    editorRef.current?.setPosition({
                      lineNumber: d.startLine,
                      column: d.startColumn,
                    });
                    editorRef.current?.focus();
                  }}
                  className={`block w-full text-left hover:underline ${
                    d.severity === 'error'
                      ? 'text-red-400'
                      : d.severity === 'warning'
                        ? 'text-amber-300'
                        : 'text-zinc-400'
                  }`}
                >
                  ({d.startLine},{d.startColumn}) {d.code}: {d.message}
                </button>
              ))}
            </div>
          )}
        </div>
      </div>

      {/* Metadata Go-To-Definition Preview Modal */}
      {metadataPreview && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/60 p-4">
          <div className="flex max-h-[80vh] w-full max-w-2xl flex-col rounded border border-[#3c3c3c] bg-[#181818] shadow-xl">
            <div className="flex items-center justify-between border-b border-[#2b2b2b] px-4 py-2.5">
              <span className="font-mono text-xs font-medium text-white">
                {metadataPreview.symbolName ?? 'Metadata Definition'} (read-only)
              </span>
              <button
                type="button"
                onClick={() => setMetadataPreview(null)}
                className="rounded p-1 text-zinc-400 hover:text-white"
              >
                <X className="h-4 w-4" />
              </button>
            </div>
            <div className="h-96 min-h-0">
              <Editor
                height="100%"
                defaultLanguage="csharp"
                theme="vs-dark"
                value={metadataPreview.previewCode ?? ''}
                options={{
                  readOnly: true,
                  fontSize: 12,
                  minimap: { enabled: false },
                  scrollBeyondLastLine: false,
                  automaticLayout: true,
                }}
              />
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
