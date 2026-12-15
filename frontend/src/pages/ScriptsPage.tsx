import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import Editor, { type Monaco } from '@monaco-editor/react';
import {
  AlertCircle,
  AlertTriangle,
  Check,
  CheckCircle2,
  ChevronDown,
  ChevronUp,
  Code2,
  FileCode2,
  FilePlus2,
  History,
  Info,
  Lightbulb,
  PanelLeft,
  Pencil,
  Play,
  Plus,
  Power,
  RotateCcw,
  Save,
  Terminal,
  Trash2,
  Wand2,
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
  buildSemanticTokenDecorations,
  defineMendakoCSharpTheme,
  ensureSemanticTokenStyles,
  MENDAKO_CSHARP_THEME,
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

    public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
    {
        if (dnsContext.NormalizedDomain.EndsWith(BlockedSuffix.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
        {
            dnsContext.Verdict = new FilterVerdict { IsBlocked = true };
            dnsContext.Response = dnsContext.CreateResponse(ReturnCode.NxDomain);
            return;
        }

        if (Next is not null)
        {
            await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
        }
    }
}`;

interface ScriptsPageProps {
  scripts: string[];
  onCompiled: () => Promise<void>;
}

interface OutputLogEntry {
  id: number;
  time: string;
  ok: boolean;
  text: string;
}

type BottomTab = 'problems' | 'output' | 'types';
type SeverityFilter = 'all' | 'error' | 'warning';

const SCRIPT_EDITOR_OPTIONS = {
  fontSize: 13,
  fontFamily: '"JetBrains Mono", Consolas, "Courier New", monospace',
  minimap: { enabled: false },
  scrollBeyondLastLine: false,
  automaticLayout: true,
  tabSize: 4,
  padding: { top: 12 },
  'semanticHighlighting.enabled': true,
  bracketPairColorization: { enabled: true },
  formatOnPaste: true,
  parameterHints: { enabled: true },
  quickSuggestions: { other: true, comments: false, strings: false },
  suggestOnTriggerCharacters: true,
  wordBasedSuggestions: 'off',
} as const;

const PREVIEW_EDITOR_OPTIONS = {
  readOnly: true,
  fontSize: 12,
  minimap: { enabled: false },
  scrollBeyondLastLine: false,
  automaticLayout: true,
  'semanticHighlighting.enabled': true,
} as const;

function getScriptModelPath(sourceId?: string | null): string {
  return sourceId ? `mendako://scripts/${sourceId}.cs` : 'mendako://scripts/scratch.cs';
}

export function ScriptsPage({ scripts, onCompiled }: ScriptsPageProps) {
  const [sources, setSources] = useState<ScriptSourceSummary[]>([]);
  const [activeSource, setActiveSource] = useState<ScriptSourceDetails | null>(null);
  const [editorSeedCode, setEditorSeedCode] = useState('');
  const [draftDirty, setDraftDirty] = useState(false);

  const [newScriptName, setNewScriptName] = useState('');
  const [mobileExplorerOpen, setMobileExplorerOpen] = useState(false);
  const [creating, setCreating] = useState(false);
  const [showCreateForm, setShowCreateForm] = useState(false);

  const [renamingId, setRenamingId] = useState<string | null>(null);
  const [renameValue, setRenameValue] = useState('');
  const [renamingSaving, setRenamingSaving] = useState(false);

  const [savingDraft, setSavingDraft] = useState(false);
  const [publishing, setPublishing] = useState(false);
  const [publishNote, setPublishNote] = useState('');
  const [outputEntries, setOutputEntries] = useState<OutputLogEntry[]>([]);
  const [publishResult, setPublishResult] = useState<PublishScriptResponse | null>(null);

  const [historyOpen, setHistoryOpen] = useState(false);
  const [rollingBackId, setRollingBackId] = useState<string | null>(null);
  const [diagnostics, setDiagnostics] = useState<ScriptDiagnosticDto[]>([]);
  const [wsStatus, setWsStatus] = useState<LanguageWsStatus>('connecting');
  const [monacoReady, setMonacoReady] = useState<Monaco | null>(null);
  const [metadataPreview, setMetadataPreview] = useState<ScriptDefinitionDto | null>(null);

  const [bottomTab, setBottomTab] = useState<BottomTab>('problems');
  const [severityFilter, setSeverityFilter] = useState<SeverityFilter>('all');
  const [panelCollapsed, setPanelCollapsed] = useState(false);
  const [panelHeight, setPanelHeight] = useState(184);

  const editorRef = useRef<MonacoStandaloneEditor | null>(null);
  const monacoRef = useRef<Monaco | null>(null);
  const wsClientRef = useRef<ScriptLanguageWsClient | null>(null);
  const semanticDecorationsRef = useRef<ReturnType<MonacoStandaloneEditor['createDecorationsCollection']> | null>(null);
  const codeRef = useRef('');
  const draftDirtyRef = useRef(false);
  const dirtyByPathRef = useRef<Map<string, boolean>>(new Map());
  const suppressOnChangeRef = useRef(false);
  const syncTimerRef = useRef<number | null>(null);
  const cursorStatusRef = useRef<HTMLSpanElement | null>(null);
  const wsLatencyRef = useRef<HTMLSpanElement | null>(null);
  const outputSeqRef = useRef(1);
  const saveHandlerRef = useRef<() => void>(() => {});
  const publishHandlerRef = useRef<() => void>(() => {});

  const appendOutput = useCallback((ok: boolean, text: string, switchToOutput = false) => {
    const time = new Date().toLocaleTimeString([], { hour12: false });
    setOutputEntries((prev) => [
      ...prev.slice(-99),
      { id: outputSeqRef.current++, time, ok, text },
    ]);
    if (switchToOutput) {
      setBottomTab('output');
      setPanelCollapsed(false);
    }
  }, []);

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

  const refreshSemanticTokens = useCallback(async (client: ScriptLanguageWsClient, targetCode: string) => {
    try {
      const data = await client.getSemanticTokens(targetCode);
      const editor = editorRef.current;
      const monaco = monacoRef.current;
      const model = editor?.getModel();
      if (!editor || !monaco || !model || editor.getValue() !== targetCode) {
        return;
      }

      ensureSemanticTokenStyles();
      if (!semanticDecorationsRef.current) {
        semanticDecorationsRef.current = editor.createDecorationsCollection();
      }
      semanticDecorationsRef.current.set(buildSemanticTokenDecorations(monaco, model, data));
    } catch {
      // Ignore transient or cancelled WS semantic token requests while typing
    }
  }, []);

  const scheduleLanguageSync = useCallback(
    (targetCode: string) => {
      if (syncTimerRef.current !== null) {
        window.clearTimeout(syncTimerRef.current);
      }
      syncTimerRef.current = window.setTimeout(() => {
        syncTimerRef.current = null;
        const client = wsClientRef.current;
        if (!client) return;
        void client.syncDiagnostics(targetCode).catch(() => {
          // Ignore transient or cancelled WS diagnostics errors while typing
        });
        void refreshSemanticTokens(client, targetCode);
      }, 40);
    },
    [refreshSemanticTokens],
  );

  const replaceActiveModelCode = useCallback(
    (targetPath: string, nextCode: string, markDirty: boolean) => {
      codeRef.current = nextCode;
      draftDirtyRef.current = markDirty;
      dirtyByPathRef.current.set(targetPath, markDirty);
      setDraftDirty(markDirty);
      setEditorSeedCode(nextCode);

      const monaco = monacoRef.current;
      const editor = editorRef.current;
      const model = monaco?.editor.getModel(monaco.Uri.parse(targetPath));
      if (model && model.getValue() !== nextCode) {
        suppressOnChangeRef.current = true;
        try {
          if (editor && editor.getModel() === model) {
            editor.executeEdits('mendako-load', [
              {
                range: model.getFullModelRange(),
                text: nextCode,
                forceMoveMarkers: true,
              },
            ]);
            editor.pushUndoStop();
          } else {
            model.setValue(nextCode);
          }
        } finally {
          suppressOnChangeRef.current = false;
        }
      }

      scheduleLanguageSync(nextCode);
    },
    [scheduleLanguageSync],
  );

  const loadSources = useCallback(
    async (selectId?: string | null) => {
      const list = await api.getScriptSources();
      setSources(list);

      if (selectId) {
        const details = await api.getScriptSource(selectId);
        const nextCode = details.draftCode ?? '';
        setActiveSource(details);
        replaceActiveModelCode(getScriptModelPath(details.id), nextCode, false);
      } else {
        setActiveSource(null);
        replaceActiveModelCode(getScriptModelPath(null), '', false);
      }
    },
    [replaceActiveModelCode],
  );

  useEffect(() => {
    void loadSources();
  }, [loadSources]);

  useEffect(() => {
    const client = new ScriptLanguageWsClient(
      applyDiagnosticsToEditor,
      (status, latency) => {
        setWsStatus((prev) => (prev === status ? prev : status));
        if (wsLatencyRef.current) {
          wsLatencyRef.current.textContent =
            status === 'connected' && typeof latency === 'number' ? ` (${latency} ms)` : '';
        }
      },
    );
    wsClientRef.current = client;

    let disposables: MonacoDisposable[] = [];
    if (monacoReady) {
      disposables = registerCSharpLanguageProviders(
        monacoReady,
        client,
        (def) => setMetadataPreview(def),
      );
      const initialValue = editorRef.current?.getValue() ?? codeRef.current;
      codeRef.current = initialValue;
      void client.syncDiagnostics(initialValue).catch(() => {});
      void refreshSemanticTokens(client, initialValue);
    }

    return () => {
      if (syncTimerRef.current !== null) {
        window.clearTimeout(syncTimerRef.current);
        syncTimerRef.current = null;
      }
      for (const d of disposables) {
        d.dispose();
      }
      semanticDecorationsRef.current?.clear();
      semanticDecorationsRef.current = null;
      client.dispose();
      wsClientRef.current = null;
    };
  }, [applyDiagnosticsToEditor, monacoReady, refreshSemanticTokens]);

  const handleEditorMount = (
    editor: MonacoStandaloneEditor,
    monaco: Monaco,
  ) => {
    editorRef.current = editor;
    monacoRef.current = monaco;
    setMonacoReady(monaco);

    editor.updateOptions({
      lightbulb: { enabled: monaco.editor.ShowLightbulbIconMode.On },
    });

    editor.onDidChangeCursorPosition((e) => {
      if (cursorStatusRef.current) {
        cursorStatusRef.current.textContent = `Ln ${e.position.lineNumber}, Col ${e.position.column}`;
      }
    });

    editor.onDidChangeModel(() => {
      const nextValue = editor.getValue();
      codeRef.current = nextValue;
      scheduleLanguageSync(nextValue);
    });

    editor.addAction({
      id: 'mendako-save-draft',
      label: 'Save Script Draft',
      keybindings: [monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS],
      run: () => {
        saveHandlerRef.current();
      },
    });

    editor.addAction({
      id: 'mendako-publish-build',
      label: 'Publish & Build Script',
      keybindings: [monaco.KeyMod.CtrlCmd | monaco.KeyMod.Shift | monaco.KeyCode.KeyB],
      run: () => {
        publishHandlerRef.current();
      },
    });
  };

  const handleCloseSource = () => {
    if (!activeSource) return;
    const currentPath = getScriptModelPath(activeSource.id);
    dirtyByPathRef.current.set(currentPath, draftDirtyRef.current);
    setPublishResult(null);
    setActiveSource(null);
    replaceActiveModelCode(getScriptModelPath(null), '', false);
  };

  const handleSelectSource = async (id: string) => {
    if (activeSource?.id === id) {
      handleCloseSource();
      return;
    }
    setPublishResult(null);
    const currentPath = getScriptModelPath(activeSource?.id);
    dirtyByPathRef.current.set(currentPath, draftDirtyRef.current);
    try {
      const details = await api.getScriptSource(id);
      const nextPath = getScriptModelPath(details.id);
      const existingModel = monacoRef.current?.editor.getModel(monacoRef.current.Uri.parse(nextPath));
      const nextCode = existingModel ? existingModel.getValue() : details.draftCode;
      const nextDirty = existingModel ? (dirtyByPathRef.current.get(nextPath) ?? false) : false;

      setActiveSource(details);
      codeRef.current = nextCode;
      draftDirtyRef.current = nextDirty;
      setDraftDirty(nextDirty);
      setEditorSeedCode(nextCode);
      scheduleLanguageSync(nextCode);
    } catch (err) {
      appendOutput(false, err instanceof Error ? err.message : 'Failed to load script.', true);
    }
  };

  const handleCreateSource = async () => {
    const trimmed = newScriptName.trim();
    if (!trimmed) return;
    const normalized = trimmed.endsWith('.cs') ? trimmed : `${trimmed}.cs`;
    setCreating(true);
    try {
      const created = await api.createScriptSource({
        scriptName: normalized,
        sourceCode: '',
      });
      setNewScriptName('');
      setShowCreateForm(false);
      await loadSources(created.id);
      appendOutput(true, `Created draft '${created.scriptName}'.`, true);
    } catch (err) {
      appendOutput(false, err instanceof Error ? err.message : 'Failed to create script.', true);
    } finally {
      setCreating(false);
    }
  };

  const handleSaveDraft = useCallback(async () => {
    if (!activeSource) return;
    const currentCode = editorRef.current?.getValue() ?? codeRef.current;
    setSavingDraft(true);
    try {
      const updated = await api.updateScriptDraft(activeSource.id, { draftCode: currentCode });
      setActiveSource(updated);
      draftDirtyRef.current = false;
      dirtyByPathRef.current.set(getScriptModelPath(updated.id), false);
      setDraftDirty(false);
      await loadSources(updated.id);
      appendOutput(true, `Draft saved for '${updated.scriptName}'.`, true);
    } catch (err) {
      appendOutput(false, err instanceof Error ? err.message : 'Failed to save draft.', true);
    } finally {
      setSavingDraft(false);
    }
  }, [activeSource, appendOutput, loadSources]);

  const handlePublish = useCallback(async () => {
    const currentCode = editorRef.current?.getValue() ?? codeRef.current;
    setPublishing(true);
    setPublishResult(null);
    try {
      let targetId = activeSource?.id;
      if (!targetId) {
        const fallbackName = `CustomScript_${Date.now()}.cs`;
        const created = await api.createScriptSource({
          scriptName: fallbackName,
          sourceCode: currentCode,
        });
        targetId = created.id;
      }

      const res = await api.publishScript(targetId, {
        code: currentCode,
        note: publishNote.trim() || undefined,
      });
      setPublishResult(res);
      if (res.success) {
        setPublishNote('');
        draftDirtyRef.current = false;
        dirtyByPathRef.current.set(getScriptModelPath(targetId), false);
        setDraftDirty(false);
        appendOutput(
          true,
          `Published v${res.version?.versionNumber ?? '?'} (${res.fromCache ? 'cache' : 'compiled'}): ${res.compiledTypes?.join(', ') || 'no DnsScript types found'}.`,
          true,
        );
        await loadSources(targetId);
        await onCompiled();
      } else {
        appendOutput(false, res.error ?? 'Compilation failed.', true);
        await loadSources(targetId);
      }
    } catch (err) {
      appendOutput(false, err instanceof Error ? err.message : 'Publish request failed.', true);
    } finally {
      setPublishing(false);
    }
  }, [activeSource?.id, appendOutput, loadSources, onCompiled, publishNote]);

  useEffect(() => {
    saveHandlerRef.current = () => {
      void handleSaveDraft();
    };
    publishHandlerRef.current = () => {
      void handlePublish();
    };
  }, [handleSaveDraft, handlePublish]);

  const handleRollback = async (version: ScriptVersionDto) => {
    if (!activeSource) return;
    setRollingBackId(version.id);
    try {
      const res = await api.rollbackScriptVersion(activeSource.id, version.id);
      setPublishResult(res);
      if (res.success) {
        replaceActiveModelCode(getScriptModelPath(activeSource.id), version.sourceCode, false);
        appendOutput(
          true,
          `Rolled back '${activeSource.scriptName}' to v${version.versionNumber} (${res.fromCache ? 'cache' : 'compiled'}).`,
          true,
        );
        await loadSources(activeSource.id);
        await onCompiled();
      } else {
        appendOutput(false, res.error ?? 'Rollback failed.', true);
      }
    } catch (err) {
      appendOutput(false, err instanceof Error ? err.message : 'Rollback request failed.', true);
    } finally {
      setRollingBackId(null);
    }
  };

  const handleToggleEnabled = async () => {
    if (!activeSource) return;
    try {
      const updated = activeSource.enabled
        ? await api.unloadScriptSource(activeSource.id)
        : await api.updateScriptDraft(activeSource.id, { enabled: true });
      setActiveSource(updated);
      await loadSources(updated.id);
      await onCompiled();
      appendOutput(
        true,
        updated.enabled
          ? `Enabled and loaded '${updated.scriptName}'.`
          : `Unloaded and disabled '${updated.scriptName}'.`,
        true,
      );
    } catch (err) {
      appendOutput(false, err instanceof Error ? err.message : 'Failed to toggle script state.', true);
    }
  };

  const startRename = (id: string, currentName: string) => {
    setRenamingId(id);
    setRenameValue(currentName);
  };

  const cancelRename = () => {
    setRenamingId(null);
    setRenameValue('');
  };

  const submitRename = async () => {
    if (!renamingId || renamingSaving) return;
    const trimmed = renameValue.trim();
    if (!trimmed) return;
    const normalized = trimmed.endsWith('.cs') ? trimmed : `${trimmed}.cs`;
    const targetId = renamingId;
    setRenamingSaving(true);
    try {
      const updated = await api.updateScriptDraft(targetId, { scriptName: normalized });
      setSources((prev) =>
        prev.map((s) => (s.id === targetId ? { ...s, scriptName: updated.scriptName } : s)),
      );
      if (activeSource?.id === targetId) {
        setActiveSource(updated);
      }
      setRenamingId(null);
      setRenameValue('');
      appendOutput(true, `Renamed script to '${updated.scriptName}'.`, true);
    } catch (err) {
      appendOutput(false, err instanceof Error ? err.message : 'Failed to rename script.', true);
    } finally {
      setRenamingSaving(false);
    }
  };

  const handleInsertTemplate = () => {
    const modelPath = getScriptModelPath(activeSource?.id);
    replaceActiveModelCode(modelPath, DEFAULT_SCRIPT_TEMPLATE, true);
  };

  const handleDeleteSource = async () => {
    if (!activeSource) return;
    const deletedId = activeSource.id;
    const deletedName = activeSource.scriptName;
    try {
      await api.deleteScriptSource(deletedId);
      const deletedPath = getScriptModelPath(deletedId);
      dirtyByPathRef.current.delete(deletedPath);
      const monaco = monacoRef.current;
      monaco?.editor.getModel(monaco.Uri.parse(deletedPath))?.dispose();
      setPublishResult(null);
      await loadSources();
      await onCompiled();
      appendOutput(true, `Deleted script '${deletedName}' and reloaded graph.`, true);
    } catch (err) {
      appendOutput(false, err instanceof Error ? err.message : 'Failed to delete script.', true);
    }
  };

  const triggerEditorAction = (actionId: string) => {
    const editor = editorRef.current;
    if (!editor) return;
    editor.focus();
    void editor.getAction(actionId)?.run();
  };

  const startResizeDrag = (event: React.MouseEvent<HTMLDivElement>) => {
    event.preventDefault();
    const startY = event.clientY;
    const startHeight = panelHeight;

    const onMouseMove = (moveEvent: MouseEvent) => {
      const next = Math.max(100, Math.min(440, startHeight + (startY - moveEvent.clientY)));
      setPanelHeight(next);
      setPanelCollapsed(false);
    };

    const onMouseUp = () => {
      window.removeEventListener('mousemove', onMouseMove);
      window.removeEventListener('mouseup', onMouseUp);
    };

    window.addEventListener('mousemove', onMouseMove);
    window.addEventListener('mouseup', onMouseUp);
  };

  const errorCount = useMemo(
    () => diagnostics.filter((d) => d.severity === 'error').length,
    [diagnostics],
  );
  const warningCount = useMemo(
    () => diagnostics.filter((d) => d.severity === 'warning').length,
    [diagnostics],
  );

  const filteredDiagnostics = useMemo(() => {
    if (severityFilter === 'all') return diagnostics;
    return diagnostics.filter((d) => d.severity === severityFilter);
  }, [diagnostics, severityFilter]);

  return (
    <div className="flex min-h-0 flex-1 flex-col bg-[#1e1e1e]">
      <div className="flex min-h-0 flex-1">
        {/* Left Explorer: Saved Scripts + Loaded Types */}
        <div className={`${mobileExplorerOpen ? 'flex w-60' : 'hidden'} shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] md:flex md:w-64`}>
          <div className="flex items-center justify-between border-b border-[#2b2b2b] px-3 py-2">
            <span className="text-[11px] font-semibold uppercase tracking-wider text-zinc-400">
              Explorer
            </span>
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
            <div className="px-3 pb-1 pt-1 text-[10px] font-semibold uppercase tracking-wider text-zinc-500">
              Scripts ({sources.length})
            </div>

            {sources.length === 0 ? (
              <div className="px-3 py-2 text-[11px] text-zinc-500">
                No saved scripts yet. Click + to create or click Publish &amp; Build directly.
              </div>
            ) : (
              sources.map((src) => {
                const selected = activeSource?.id === src.id;
                const isRenaming = renamingId === src.id;

                if (isRenaming) {
                  return (
                    <div
                      key={src.id}
                      className="flex items-center gap-1 bg-[#2a2d2e] px-2 py-1"
                    >
                      <input
                        type="text"
                        autoFocus
                        value={renameValue}
                        disabled={renamingSaving}
                        onChange={(e) => setRenameValue(e.target.value)}
                        onKeyDown={(e) => {
                          if (e.key === 'Enter') {
                            e.preventDefault();
                            void submitRename();
                          } else if (e.key === 'Escape') {
                            e.preventDefault();
                            cancelRename();
                          }
                        }}
                        className="min-w-0 flex-1 rounded border border-[var(--accent)] bg-[#1e1e1e] px-1.5 py-0.5 font-mono text-xs text-white focus:outline-none"
                      />
                      <button
                        type="button"
                        disabled={renamingSaving || !renameValue.trim()}
                        onClick={() => void submitRename()}
                        title="Confirm rename"
                        className="rounded p-0.5 text-emerald-400 hover:bg-[#3c3c3c] disabled:opacity-40"
                      >
                        <Check className="h-3.5 w-3.5" />
                      </button>
                      <button
                        type="button"
                        disabled={renamingSaving}
                        onClick={cancelRename}
                        title="Cancel"
                        className="rounded p-0.5 text-zinc-400 hover:bg-[#3c3c3c] hover:text-white"
                      >
                        <X className="h-3.5 w-3.5" />
                      </button>
                    </div>
                  );
                }

                return (
                  <div
                    key={src.id}
                    className={`group flex w-full items-center justify-between gap-1 px-3 py-1.5 text-xs ${
                      selected
                        ? 'bg-[#2a2d2e] text-white'
                        : 'text-zinc-400 hover:bg-[#232627] hover:text-zinc-200'
                    }`}
                  >
                    <button
                      type="button"
                      onClick={() => {
                        void handleSelectSource(src.id);
                        setMobileExplorerOpen(false);
                      }}
                      onDoubleClick={() => startRename(src.id, src.scriptName)}
                      className="flex min-w-0 flex-1 items-center gap-2 text-left"
                    >
                      <FileCode2
                        className={`h-3.5 w-3.5 shrink-0 ${
                          src.lastCompileError
                            ? 'text-red-400'
                            : src.enabled
                              ? 'text-zinc-300'
                              : 'text-zinc-600'
                        }`}
                      />
                      <span
                        className={`truncate ${
                          src.lastCompileError
                            ? 'text-red-300'
                            : selected && errorCount > 0
                              ? 'text-red-300'
                              : ''
                        }`}
                      >
                        {src.scriptName}
                      </span>
                    </button>
                    <span className="flex shrink-0 items-center gap-1 text-[10px]">
                      <button
                        type="button"
                        onClick={(e) => {
                          e.stopPropagation();
                          startRename(src.id, src.scriptName);
                        }}
                        title="Rename script"
                        className="hidden rounded p-0.5 text-zinc-400 hover:bg-[#3c3c3c] hover:text-white group-hover:inline-flex"
                      >
                        <Pencil className="h-3 w-3" />
                      </button>
                      {(src.hasDraftChanges || (selected && draftDirty)) && (
                        <span title="Unsaved / unpublished changes" className="text-amber-400">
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
                  </div>
                );
              })
            )}

            <div className="mt-4 px-3 pb-1 text-[10px] font-semibold uppercase tracking-wider text-zinc-500">
              Loaded DNS Types ({scripts.length})
            </div>

            {scripts.map((script) => (
              <div
                key={script}
                title={script}
                className="flex items-center gap-2 px-3 py-1 text-xs text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
              >
                <Code2 className="h-3.5 w-3.5 shrink-0 text-teal-400/70" />
                <span className="truncate">{script.split('.').pop()}</span>
              </div>
            ))}
          </div>
        </div>

        {/* Main Editor Column */}
        <div className="flex min-w-0 flex-1 flex-col">
          {/* Editor Tab Bar & Toolbar */}
          <div className="flex h-10 shrink-0 items-center justify-between border-b border-[#2b2b2b] bg-[#181818] pr-3">
            <div className="flex h-full min-w-0 items-center">
              <button
                type="button"
                onClick={() => setMobileExplorerOpen((v) => !v)}
                title="Toggle scripts explorer"
                className="flex h-full items-center border-r border-[#2b2b2b] px-2.5 text-zinc-400 hover:text-white md:hidden"
              >
                <PanelLeft className="h-3.5 w-3.5" />
              </button>
              <div className="flex h-full items-center border-r border-[#2b2b2b] border-t-2 border-t-[var(--accent)] bg-[#1e1e1e] px-3 text-xs text-white">
                <FileCode2 className="mr-2 h-3.5 w-3.5 text-teal-400" />
                <span
                  onDoubleClick={() => {
                    if (activeSource) startRename(activeSource.id, activeSource.scriptName);
                  }}
                  title={activeSource ? 'Double-click to rename' : undefined}
                  className={`truncate ${errorCount > 0 ? 'text-red-300' : ''}`}
                >
                  {activeSource?.scriptName ?? 'ScratchScript.cs'}
                </span>
                {activeSource && (
                  <>
                    <button
                      type="button"
                      onClick={() => startRename(activeSource.id, activeSource.scriptName)}
                      title="Rename script"
                      className="ml-1.5 rounded p-0.5 text-zinc-500 hover:bg-[#2a2d2e] hover:text-white"
                    >
                      <Pencil className="h-3 w-3" />
                    </button>
                    <button
                      type="button"
                      onClick={handleCloseSource}
                      title="Close script"
                      className="ml-1 rounded p-0.5 text-zinc-500 hover:bg-[#2a2d2e] hover:text-white"
                    >
                      <X className="h-3 w-3" />
                    </button>
                  </>
                )}
                {draftDirty && <span className="ml-1.5 text-amber-400">●</span>}
                {errorCount > 0 && (
                  <span className="ml-2 rounded bg-red-500/20 px-1.5 py-0.2 font-mono text-[10px] text-red-300">
                    {errorCount}
                  </span>
                )}
              </div>
              {activeSource?.activeVersionNumber && (
                <span className="ml-3 hidden text-[11px] text-zinc-400 xl:inline">
                  v{activeSource.activeVersionNumber}
                  {!activeSource.enabled ? ' (unloaded)' : ''}
                </span>
              )}
            </div>

            <div className="flex items-center gap-1.5">
              <button
                type="button"
                onClick={handleInsertTemplate}
                title="Insert starter DnsScript template"
                className="hidden items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-xs text-zinc-300 transition hover:border-zinc-500 hover:text-white md:inline-flex"
              >
                <FilePlus2 className="h-3 w-3" />
                Template
              </button>

              <button
                type="button"
                onClick={() => triggerEditorAction('editor.action.quickFix')}
                title="Quick Fix / Refactoring (Ctrl+.)"
                className="hidden items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-xs text-zinc-300 transition hover:border-amber-400/50 hover:text-amber-300 sm:inline-flex"
              >
                <Lightbulb className="h-3 w-3" />
                Actions
              </button>

              <button
                type="button"
                onClick={() => triggerEditorAction('editor.action.formatDocument')}
                title="Format Document (Shift+Alt+F)"
                className="hidden items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-xs text-zinc-300 transition hover:border-zinc-500 hover:text-white sm:inline-flex"
              >
                <Wand2 className="h-3 w-3" />
                Format
              </button>

              {activeSource && (
                <>
                  <button
                    type="button"
                    onClick={() => void handleSaveDraft()}
                    disabled={savingDraft}
                    title="Save Draft (Ctrl+S)"
                    className="inline-flex items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1 text-xs text-zinc-200 transition hover:border-zinc-500 disabled:opacity-50"
                  >
                    <Save className="h-3 w-3" />
                    {savingDraft ? 'Saving...' : 'Save'}
                  </button>

                  <button
                    type="button"
                    onClick={() => setHistoryOpen((prev) => !prev)}
                    className={`inline-flex items-center gap-1 rounded border px-2 py-1 text-xs transition ${
                      historyOpen
                        ? 'border-[var(--accent)] bg-[#252526] text-white'
                        : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-200 hover:border-zinc-500'
                    }`}
                  >
                    <History className="h-3 w-3" />
                    v{activeSource.versions.length}
                  </button>

                  <button
                    type="button"
                    onClick={() => void handleToggleEnabled()}
                    title={activeSource.enabled ? 'Unload & Disable' : 'Enable & Load'}
                    className="hidden items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-xs text-zinc-300 hover:border-zinc-500 lg:inline-flex"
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
                placeholder="Version note"
                className="hidden w-28 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-xs text-zinc-200 focus:border-[var(--accent)] focus:outline-none xl:block"
              />

              <button
                type="button"
                onClick={() => void handlePublish()}
                disabled={publishing}
                title="Compile & Publish (Ctrl+Shift+B)"
                className="inline-flex shrink-0 items-center gap-1.5 whitespace-nowrap rounded bg-[var(--accent)] px-3 py-1 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
              >
                <Play className="h-3 w-3" />
                {publishing ? 'Building...' : 'Publish & Build'}
              </button>
            </div>
          </div>

          {/* Code Editor + Optional Version History Drawer */}
          <div className="flex min-h-0 flex-1">
            <div className="min-w-0 flex-1 bg-[#1e1e1e]">
              <Editor
                height="100%"
                path={getScriptModelPath(activeSource?.id)}
                defaultLanguage="csharp"
                defaultValue={editorSeedCode}
                keepCurrentModel
                beforeMount={defineMendakoCSharpTheme}
                theme={MENDAKO_CSHARP_THEME}
                onMount={handleEditorMount}
                onChange={(value) => {
                  if (suppressOnChangeRef.current) return;
                  const next = value ?? '';
                  codeRef.current = next;
                  if (!draftDirtyRef.current) {
                    draftDirtyRef.current = true;
                    dirtyByPathRef.current.set(getScriptModelPath(activeSource?.id), true);
                    setDraftDirty(true);
                  }
                  scheduleLanguageSync(next);
                }}
                options={SCRIPT_EDITOR_OPTIONS}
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
                                replaceActiveModelCode(
                                  getScriptModelPath(activeSource.id),
                                  ver.sourceCode,
                                  true,
                                );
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

          {/* Resizable IDE Bottom Drawer (Problems / Output / Types) */}
          <div
            onMouseDown={startResizeDrag}
            title="Drag to resize panel"
            className="h-1 shrink-0 cursor-row-resize border-t border-[#2b2b2b] bg-[#181818] transition hover:bg-[var(--accent)]"
          />

          <div
            style={panelCollapsed ? undefined : { height: panelHeight }}
            className="flex shrink-0 flex-col bg-[#181818]"
          >
            {/* Panel Tabs */}
            <div className="flex h-8 shrink-0 items-center justify-between border-b border-[#2b2b2b] px-3">
              <div className="flex h-full items-center gap-4 text-[11px] font-medium uppercase tracking-wide">
                <button
                  type="button"
                  onClick={() => {
                    setBottomTab('problems');
                    setPanelCollapsed(false);
                  }}
                  className={`flex h-full items-center gap-1.5 border-b-2 transition ${
                    bottomTab === 'problems' && !panelCollapsed
                      ? 'border-[var(--accent)] text-white'
                      : 'border-transparent text-zinc-400 hover:text-zinc-200'
                  }`}
                >
                  <span>Problems</span>
                  {(errorCount > 0 || warningCount > 0) && (
                    <span
                      className={`rounded-full px-1.5 py-0.2 font-mono text-[10px] ${
                        errorCount > 0
                          ? 'bg-red-500/20 text-red-300'
                          : 'bg-amber-500/20 text-amber-300'
                      }`}
                    >
                      {diagnostics.length}
                    </span>
                  )}
                </button>

                <button
                  type="button"
                  onClick={() => {
                    setBottomTab('output');
                    setPanelCollapsed(false);
                  }}
                  className={`flex h-full items-center gap-1.5 border-b-2 transition ${
                    bottomTab === 'output' && !panelCollapsed
                      ? 'border-[var(--accent)] text-white'
                      : 'border-transparent text-zinc-400 hover:text-zinc-200'
                  }`}
                >
                  <Terminal className="h-3 w-3" />
                  <span>Output</span>
                  {outputEntries.length > 0 && (
                    <span className="rounded-full bg-[#2a2d2e] px-1.5 py-0.2 font-mono text-[10px] text-zinc-300">
                      {outputEntries.length}
                    </span>
                  )}
                </button>

                <button
                  type="button"
                  onClick={() => {
                    setBottomTab('types');
                    setPanelCollapsed(false);
                  }}
                  className={`flex h-full items-center gap-1.5 border-b-2 transition ${
                    bottomTab === 'types' && !panelCollapsed
                      ? 'border-[var(--accent)] text-white'
                      : 'border-transparent text-zinc-400 hover:text-zinc-200'
                  }`}
                >
                  <Code2 className="h-3 w-3" />
                  <span>Loaded Types ({scripts.length})</span>
                </button>
              </div>

              <div className="flex items-center gap-2">
                {bottomTab === 'problems' && !panelCollapsed && (
                  <div className="flex items-center gap-1 text-[11px]">
                    {(['all', 'error', 'warning'] as SeverityFilter[]).map((mode) => (
                      <button
                        key={mode}
                        type="button"
                        onClick={() => setSeverityFilter(mode)}
                        className={`rounded px-1.5 py-0.5 capitalize ${
                          severityFilter === mode
                            ? 'bg-[#2a2d2e] text-white'
                            : 'text-zinc-500 hover:text-zinc-300'
                        }`}
                      >
                        {mode}
                      </button>
                    ))}
                  </div>
                )}

                {bottomTab === 'output' && !panelCollapsed && outputEntries.length > 0 && (
                  <button
                    type="button"
                    onClick={() => setOutputEntries([])}
                    className="rounded px-1.5 py-0.5 text-[11px] text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
                  >
                    Clear
                  </button>
                )}

                <button
                  type="button"
                  onClick={() => setPanelCollapsed((prev) => !prev)}
                  title={panelCollapsed ? 'Expand panel' : 'Collapse panel'}
                  className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
                >
                  {panelCollapsed ? (
                    <ChevronUp className="h-3.5 w-3.5" />
                  ) : (
                    <ChevronDown className="h-3.5 w-3.5" />
                  )}
                </button>
              </div>
            </div>

            {!panelCollapsed && (
              <div className="min-h-0 flex-1 overflow-y-auto px-3 py-2">
                {bottomTab === 'problems' && (
                  filteredDiagnostics.length === 0 ? (
                    <div className="flex h-full items-center text-xs text-zinc-500">
                      No problems detected in the workspace.
                    </div>
                  ) : (
                    <div className="space-y-0.5 font-mono text-xs">
                      {filteredDiagnostics.map((d, idx) => (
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
                          className="flex w-full items-start gap-2 rounded px-2 py-1 text-left transition hover:bg-[#232627]"
                        >
                          {d.severity === 'error' ? (
                            <AlertCircle className="mt-0.5 h-3.5 w-3.5 shrink-0 text-red-400" />
                          ) : d.severity === 'warning' ? (
                            <AlertTriangle className="mt-0.5 h-3.5 w-3.5 shrink-0 text-amber-400" />
                          ) : (
                            <Info className="mt-0.5 h-3.5 w-3.5 shrink-0 text-sky-400" />
                          )}
                          <span className="min-w-0 flex-1 break-words text-zinc-200">
                            {d.message}
                          </span>
                          <span className="shrink-0 text-[11px] text-zinc-500">
                            {d.code} [Ln {d.startLine}, Col {d.startColumn}]
                          </span>
                        </button>
                      ))}
                    </div>
                  )
                )}

                {bottomTab === 'output' && (
                  <div className="space-y-1.5 font-mono text-xs">
                    {outputEntries.length === 0 ? (
                      <div className="text-zinc-500">
                        Build, draft, and compilation logs will appear here. Press Ctrl+Shift+B to publish.
                      </div>
                    ) : (
                      outputEntries.map((entry) => (
                        <div
                          key={entry.id}
                          className={`whitespace-pre-wrap break-words ${
                            entry.ok ? 'text-emerald-300' : 'text-red-400'
                          }`}
                        >
                          <span className="mr-2 text-zinc-500">[{entry.time}]</span>
                          {entry.text}
                        </div>
                      ))
                    )}

                    {publishResult?.success && publishResult.compiledTypes && (
                      <div className="pt-1 text-zinc-400">
                        Active compiled types: {publishResult.compiledTypes.join(', ') || 'None'}
                      </div>
                    )}
                  </div>
                )}

                {bottomTab === 'types' && (
                  <div className="grid grid-cols-1 gap-1.5 font-mono text-xs sm:grid-cols-2 lg:grid-cols-3">
                    {scripts.length === 0 ? (
                      <div className="text-zinc-500">No compiled DnsScript types loaded.</div>
                    ) : (
                      scripts.map((script) => (
                        <div
                          key={script}
                          className="flex items-center gap-2 rounded border border-[#2b2b2b] bg-[#1e1e1e] px-2.5 py-1.5 text-zinc-300"
                        >
                          <Code2 className="h-3.5 w-3.5 shrink-0 text-teal-400" />
                          <span className="truncate" title={script}>
                            {script}
                          </span>
                        </div>
                      ))
                    )}
                  </div>
                )}
              </div>
            )}
          </div>
        </div>
      </div>

      {/* IDE Bottom Status Bar */}
      <div className="flex h-6 shrink-0 items-center justify-between border-t border-[#2b2b2b] bg-[#161616] px-3 font-mono text-[11px] text-zinc-400">
        <div className="flex items-center gap-3">
          <span className="flex items-center gap-1.5">
            <span
              className={`h-2 w-2 rounded-full ${
                wsStatus === 'connected'
                  ? 'bg-emerald-400'
                  : wsStatus === 'connecting'
                    ? 'bg-amber-400'
                    : 'bg-red-400'
              }`}
            />
            <span>
              Roslyn: {wsStatus}
              <span ref={wsLatencyRef} />
            </span>
          </span>

          <button
            type="button"
            onClick={() => {
              setBottomTab('problems');
              setPanelCollapsed(false);
            }}
            className="flex items-center gap-2 rounded px-1 hover:bg-[#2a2d2e] hover:text-white"
          >
            <span className={errorCount > 0 ? 'text-red-400' : ''}>
              {errorCount} Error(s)
            </span>
            <span className={warningCount > 0 ? 'text-amber-400' : ''}>
              {warningCount} Warning(s)
            </span>
          </button>
        </div>

        <div className="flex items-center gap-4">
          <span className="hidden text-zinc-500 lg:inline">
            Ctrl+. Quick Fix · F2 Rename · Shift+Alt+F Format
          </span>
          <span ref={cursorStatusRef}>Ln 1, Col 1</span>
          <span className="hidden sm:inline">Spaces: 4</span>
          <span>C#</span>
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
                beforeMount={defineMendakoCSharpTheme}
                theme={MENDAKO_CSHARP_THEME}
                value={metadataPreview.previewCode ?? ''}
                options={PREVIEW_EDITOR_OPTIONS}
              />
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
