import { useCallback, useEffect, useState } from 'react';
import Editor from '@monaco-editor/react';
import {
  addEdge,
  Background,
  Controls,
  ReactFlow,
  useEdgesState,
  useNodesState,
  type Connection,
  type Edge,
  type Node,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import {
  ChevronDown,
  ChevronRight,
  Code2,
  Database,
  FileCode2,
  Home,
  Layers,
  Menu,
  PanelLeftClose,
  PanelLeftOpen,
  Play,
  Plus,
  RefreshCw,
  Server,
  Terminal,
} from 'lucide-react';

interface NodeProperty {
  key: string;
  label: string;
  description?: string;
  readOnly: boolean;
  value?: string | null;
}

interface PipelineNode {
  id: string;
  name: string;
  nextId?: string | null;
  properties: NodeProperty[];
}

interface CompileResult {
  success: boolean;
  compiledTypes?: string[];
  error?: string;
}

interface DbTable {
  name: string;
  columns: string[];
  rows: Record<string, unknown>[];
}

type TabId = 'home' | 'pipeline' | 'scripts' | 'database';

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

export default function App() {
  const [activeTab, setActiveTab] = useState<TabId>('home');
  const [sidebarOpen, setSidebarOpen] = useState(true);
  const [mobileMenuOpen, setMobileMenuOpen] = useState(false);
  const [dnsGroupOpen, setDnsGroupOpen] = useState(true);

  const [isDebug, setIsDebug] = useState(false);
  const [scripts, setScripts] = useState<string[]>([]);
  const [loading, setLoading] = useState(false);

  // React Flow state
  const [rfNodes, setRfNodes, onNodesChange] = useNodesState<Node>([]);
  const [rfEdges, setRfEdges, onEdgesChange] = useEdgesState<Edge>([]);

  // Monaco / Scripts state
  const [selectedScriptName, setSelectedScriptName] = useState<string>('DomainFilterScript.cs');
  const [code, setCode] = useState(DEFAULT_SCRIPT_TEMPLATE);
  const [compiling, setCompiling] = useState(false);
  const [compileResult, setCompileResult] = useState<CompileResult | null>(null);

  // Debug DB state
  const [dbTables, setDbTables] = useState<DbTable[]>([]);
  const [selectedTable, setSelectedTable] = useState<string | null>(null);

  const fetchAll = useCallback(async () => {
    setLoading(true);
    try {
      const [pipelineRes, scriptsRes, debugInfoRes] = await Promise.all([
        fetch('/api/pipeline'),
        fetch('/api/scripts'),
        fetch('/api/debug/info'),
      ]);

      if (pipelineRes.ok) {
        const pipelineData = (await pipelineRes.json()) as PipelineNode[];
        const nextNodes: Node[] = pipelineData.map((node, index) => {
          const shortName = node.name.split('.').pop() ?? node.name;
          const propSummary = node.properties
            .filter((p) => p.key !== 'NextId')
            .map((p) => `${p.label}: ${p.value ?? 'null'}`)
            .join('\n');

          return {
            id: node.id,
            position: { x: 80 + index * 320, y: 140 },
            data: {
              label: propSummary ? `${shortName}\n${propSummary}` : shortName,
            },
            style: {
              background: '#181818',
              color: '#ffffff',
              border: '1px solid #3c3c3c',
              borderRadius: '6px',
              padding: '10px 14px',
              fontSize: '12px',
              whiteSpace: 'pre-line',
              minWidth: '200px',
            },
          };
        });

        const nextEdges: Edge[] = pipelineData
          .filter((node) => node.nextId)
          .map((node) => ({
            id: `${node.id}->${node.nextId}`,
            source: node.id,
            target: node.nextId!,
            animated: true,
            style: { stroke: '#ffffff' },
          }));

        setRfNodes(nextNodes);
        setRfEdges(nextEdges);
      }

      if (scriptsRes.ok) {
        const scriptsData = (await scriptsRes.json()) as string[];
        setScripts(scriptsData);
      }

      if (debugInfoRes.ok) {
        const debugInfo = (await debugInfoRes.json()) as { isDebug: boolean };
        setIsDebug(debugInfo.isDebug);

        if (debugInfo.isDebug) {
          const dbRes = await fetch('/api/debug/db');
          if (dbRes.ok) {
            const dbData = (await dbRes.json()) as { tables: DbTable[] };
            setDbTables(dbData.tables);
            setSelectedTable((prev) =>
              prev && dbData.tables.some((t) => t.name === prev)
                ? prev
                : (dbData.tables[0]?.name ?? null),
            );
          }
        }
      }
    } catch {
      // Ignore network errors when backend is offline
    } finally {
      setLoading(false);
    }
  }, [setRfEdges, setRfNodes]);

  useEffect(() => {
    void fetchAll();
  }, [fetchAll]);

  const onConnect = useCallback(
    (connection: Connection) => {
      setRfEdges((eds) => addEdge({ ...connection, animated: true, style: { stroke: '#ffffff' } }, eds));
    },
    [setRfEdges],
  );

  const handleCompile = async () => {
    setCompiling(true);
    setCompileResult(null);
    try {
      const res = await fetch('/api/scripts/compile', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ code }),
      });
      const data = (await res.json()) as CompileResult;
      setCompileResult(data);
      if (data.success) {
        await fetchAll();
      }
    } catch (err) {
      setCompileResult({
        success: false,
        error: err instanceof Error ? err.message : 'Compilation request failed.',
      });
    } finally {
      setCompiling(false);
    }
  };

  const selectTab = (tab: TabId) => {
    setActiveTab(tab);
    setMobileMenuOpen(false);
  };

  const resetToTemplate = () => {
    setSelectedScriptName('NewDnsScript.cs');
    setCode(DEFAULT_SCRIPT_TEMPLATE);
    setCompileResult(null);
  };

  const tabTitle: Record<TabId, string> = {
    home: 'Home',
    pipeline: 'Pipeline',
    scripts: 'Scripts',
    database: 'Database',
  };

  const activeDbTable = dbTables.find((t) => t.name === selectedTable) ?? null;

  return (
    <div className="flex h-screen overflow-hidden bg-[#1e1e1e] text-[#cccccc]">
      {/* Mobile backdrop */}
      {mobileMenuOpen && (
        <div
          className="fixed inset-0 z-30 bg-black/75 lg:hidden"
          onClick={() => setMobileMenuOpen(false)}
        />
      )}

      {/* Left Sidebar */}
      <aside
        className={`fixed inset-y-0 left-0 z-40 flex flex-col border-r border-[#2b2b2b] bg-[#181818] transition-all duration-150 lg:static ${
          mobileMenuOpen ? 'translate-x-0' : '-translate-x-full lg:translate-x-0'
        } ${sidebarOpen ? 'w-60' : 'w-14'}`}
      >
        {/* Brand */}
        <div className="flex h-12 items-center justify-between border-b border-[#2b2b2b] px-3">
          {sidebarOpen && (
            <div className="flex items-center gap-2.5">
              <div className="flex h-6 w-6 items-center justify-center rounded bg-white text-black">
                <Server className="h-3.5 w-3.5" />
              </div>
              <span className="text-sm font-semibold text-white">Mendako</span>
            </div>
          )}
          <button
            type="button"
            onClick={() => setSidebarOpen((v) => !v)}
            className="hidden rounded p-1.5 text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white lg:inline-flex"
            title={sidebarOpen ? 'Collapse menu' : 'Expand menu'}
          >
            {sidebarOpen ? (
              <PanelLeftClose className="h-4 w-4" />
            ) : (
              <PanelLeftOpen className="h-4 w-4" />
            )}
          </button>
        </div>

        {/* Navigation */}
        <nav className="flex-1 space-y-1 overflow-y-auto p-2">
          <button
            type="button"
            onClick={() => selectTab('home')}
            className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
              activeTab === 'home'
                ? 'bg-white text-black'
                : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
            }`}
          >
            <Home className="h-4 w-4 shrink-0" />
            {sidebarOpen && <span>Home</span>}
          </button>

          {/* Dropdown Group: DNS Engine */}
          <div className="pt-2">
            {sidebarOpen ? (
              <button
                type="button"
                onClick={() => setDnsGroupOpen((v) => !v)}
                className="flex w-full items-center justify-between px-2.5 py-1.5 text-xs font-medium text-zinc-500 hover:text-zinc-300"
              >
                <span>DNS Engine</span>
                {dnsGroupOpen ? (
                  <ChevronDown className="h-3.5 w-3.5" />
                ) : (
                  <ChevronRight className="h-3.5 w-3.5" />
                )}
              </button>
            ) : (
              <div className="my-2 border-t border-[#2b2b2b]" />
            )}

            {(dnsGroupOpen || !sidebarOpen) && (
              <div className="mt-0.5 space-y-1">
                <button
                  type="button"
                  onClick={() => selectTab('pipeline')}
                  className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
                    activeTab === 'pipeline'
                      ? 'bg-white text-black'
                      : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
                  }`}
                >
                  <Layers className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>Pipeline</span>}
                </button>

                <button
                  type="button"
                  onClick={() => selectTab('scripts')}
                  className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
                    activeTab === 'scripts'
                      ? 'bg-white text-black'
                      : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
                  }`}
                >
                  <Code2 className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>Scripts</span>}
                </button>
              </div>
            )}
          </div>

          {/* Debug-only Database Tab */}
          {isDebug && (
            <div className="pt-2">
              <div className="my-2 border-t border-[#2b2b2b]" />
              <button
                type="button"
                onClick={() => selectTab('database')}
                className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
                  activeTab === 'database'
                    ? 'bg-white text-black'
                    : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
                }`}
              >
                <Database className="h-4 w-4 shrink-0" />
                {sidebarOpen && <span>Database</span>}
              </button>
            </div>
          )}
        </nav>
      </aside>

      {/* Main Content */}
      <div className="flex min-w-0 flex-1 flex-col overflow-hidden">
        {/* Top Bar */}
        <header className="flex h-12 shrink-0 items-center justify-between border-b border-[#2b2b2b] bg-[#181818] px-4">
          <div className="flex items-center gap-3">
            <button
              type="button"
              onClick={() => setMobileMenuOpen(true)}
              className="rounded p-1.5 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white lg:hidden"
            >
              <Menu className="h-4 w-4" />
            </button>
            <h1 className="text-sm font-medium text-white">{tabTitle[activeTab]}</h1>
          </div>

          <button
            type="button"
            onClick={() => void fetchAll()}
            disabled={loading}
            className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1 text-xs font-medium text-white transition hover:border-white disabled:opacity-50"
          >
            <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} />
            Refresh
          </button>
        </header>

        {/* TAB: HOME (Empty) */}
        {activeTab === 'home' && <main className="flex-1 bg-[#1e1e1e]" />}

        {/* TAB: PIPELINE (React Flow) */}
        {activeTab === 'pipeline' && (
          <div className="min-h-0 flex-1 bg-[#1e1e1e]">
            <ReactFlow
              nodes={rfNodes}
              edges={rfEdges}
              onNodesChange={onNodesChange}
              onEdgesChange={onEdgesChange}
              onConnect={onConnect}
              fitView
            >
              <Background color="#2b2b2b" gap={20} />
              <Controls />
            </ReactFlow>
          </div>
        )}

        {/* TAB: SCRIPTS (VS Code + Monaco Editor) */}
        {activeTab === 'scripts' && (
          <div className="flex min-h-0 flex-1 bg-[#1e1e1e]">
            {/* Explorer Pane */}
            <div className="hidden w-60 shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] md:flex">
              <div className="flex items-center justify-between border-b border-[#2b2b2b] px-3 py-2">
                <span className="text-xs font-medium text-zinc-400">Scripts</span>
                <button
                  type="button"
                  onClick={resetToTemplate}
                  title="New script template"
                  className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
                >
                  <Plus className="h-3.5 w-3.5" />
                </button>
              </div>

              <div className="flex-1 overflow-y-auto py-1">
                <button
                  type="button"
                  onClick={resetToTemplate}
                  className="flex w-full items-center gap-2 bg-[#2a2d2e] px-3 py-1.5 text-left text-xs text-white"
                >
                  <FileCode2 className="h-3.5 w-3.5 shrink-0 text-zinc-300" />
                  <span className="truncate">{selectedScriptName}</span>
                </button>

                <div className="mt-3 px-3 pb-1 text-[11px] font-medium text-zinc-500">
                  Loaded Types ({scripts.length})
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

            {/* Editor + Output Column */}
            <div className="flex min-w-0 flex-1 flex-col">
              {/* Editor Tab Bar */}
              <div className="flex h-9 shrink-0 items-center justify-between border-b border-[#2b2b2b] bg-[#181818] pr-3">
                <div className="flex h-full items-center border-r border-[#2b2b2b] border-t-2 border-t-white bg-[#1e1e1e] px-3 text-xs text-white">
                  <FileCode2 className="mr-2 h-3.5 w-3.5 text-zinc-400" />
                  {selectedScriptName}
                </div>

                <button
                  type="button"
                  onClick={() => void handleCompile()}
                  disabled={compiling}
                  className="inline-flex items-center gap-1.5 rounded bg-white px-3 py-1 text-xs font-semibold text-black transition hover:bg-zinc-200 disabled:opacity-50"
                >
                  <Play className="h-3 w-3" />
                  {compiling ? 'Compiling...' : 'Compile & Load'}
                </button>
              </div>

              {/* Monaco Editor */}
              <div className="min-h-0 flex-1 bg-[#1e1e1e]">
                <Editor
                  height="100%"
                  defaultLanguage="csharp"
                  theme="vs-dark"
                  value={code}
                  onChange={(value) => setCode(value ?? '')}
                  options={{
                    fontSize: 13,
                    fontFamily: '"JetBrains Mono", Consolas, "Courier New", monospace',
                    minimap: { enabled: false },
                    scrollBeyondLastLine: false,
                    automaticLayout: true,
                    tabSize: 4,
                    padding: { top: 12 },
                  }}
                />
              </div>

              {/* Output / Diagnostics Panel */}
              <div className="h-36 shrink-0 overflow-y-auto border-t border-[#2b2b2b] bg-[#181818] p-3">
                <div className="mb-2 flex items-center gap-2 text-xs font-medium text-zinc-400">
                  <Terminal className="h-3.5 w-3.5" />
                  Output
                </div>

                {!compileResult ? (
                  <div className="text-xs text-zinc-500">
                    Ready. Edit C# DnsScript and click Compile &amp; Load.
                  </div>
                ) : compileResult.success ? (
                  <div className="font-mono text-xs text-white">
                    [OK] Compiled &amp; loaded:{' '}
                    {compileResult.compiledTypes?.join(', ') || 'No DnsScript types found'}
                  </div>
                ) : (
                  <pre className="whitespace-pre-wrap break-words font-mono text-xs text-zinc-300">
                    {compileResult.error}
                  </pre>
                )}
              </div>
            </div>
          </div>
        )}

        {/* TAB: DATABASE (Debug only) */}
        {activeTab === 'database' && isDebug && (
          <div className="flex min-h-0 flex-1 bg-[#1e1e1e]">
            {/* Table List */}
            <div className="w-56 shrink-0 border-r border-[#2b2b2b] bg-[#181818] p-2">
              <div className="px-2 py-1.5 text-xs font-medium text-zinc-400">
                Tables ({dbTables.length})
              </div>
              <div className="mt-1 space-y-1">
                {dbTables.map((t) => (
                  <button
                    key={t.name}
                    type="button"
                    onClick={() => setSelectedTable(t.name)}
                    className={`flex w-full items-center justify-between rounded px-2.5 py-1.5 text-left text-xs transition ${
                      selectedTable === t.name
                        ? 'bg-white text-black font-medium'
                        : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
                    }`}
                  >
                    <span className="truncate">{t.name}</span>
                    <span className="text-[11px] opacity-70">{t.rows.length}</span>
                  </button>
                ))}
              </div>
            </div>

            {/* Table Rows */}
            <div className="min-w-0 flex-1 overflow-auto p-4">
              {!activeDbTable ? (
                <div className="text-xs text-zinc-500">Select a table to inspect rows.</div>
              ) : (
                <div className="overflow-x-auto rounded border border-[#2b2b2b]">
                  <table className="w-full border-collapse text-left text-xs">
                    <thead className="border-b border-[#2b2b2b] bg-[#181818] text-zinc-300">
                      <tr>
                        {activeDbTable.columns.map((col) => (
                          <th key={col} className="px-3 py-2 font-medium">
                            {col}
                          </th>
                        ))}
                      </tr>
                    </thead>
                    <tbody className="divide-y divide-[#2b2b2b]">
                      {activeDbTable.rows.length === 0 ? (
                        <tr>
                          <td
                            colSpan={Math.max(activeDbTable.columns.length, 1)}
                            className="px-3 py-4 text-center text-zinc-500"
                          >
                            No rows
                          </td>
                        </tr>
                      ) : (
                        activeDbTable.rows.map((row, idx) => (
                          <tr key={idx} className="hover:bg-[#252526]">
                            {activeDbTable.columns.map((col) => (
                              <td key={col} className="px-3 py-2 font-mono text-zinc-200">
                                {row[col] === null || row[col] === undefined
                                  ? 'null'
                                  : String(row[col])}
                              </td>
                            ))}
                          </tr>
                        ))
                      )}
                    </tbody>
                  </table>
                </div>
              )}
            </div>
          </div>
        )}
      </div>
    </div>
  );
}
