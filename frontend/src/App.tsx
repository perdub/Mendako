import { useCallback, useEffect, useState } from 'react';
import Editor from '@monaco-editor/react';
import {
  ChevronDown,
  ChevronRight,
  Code2,
  FileCode2,
  Layers,
  LayoutDashboard,
  Menu,
  PanelLeftClose,
  PanelLeftOpen,
  Play,
  Plus,
  RefreshCw,
  Server,
  Terminal,
} from 'lucide-react';

interface ServerStatus {
  service: string;
  status: string;
  transports: string[];
  pipelineNodeCount: number;
  discoveredScriptCount: number;
  utcTime: string;
}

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

type TabId = 'overview' | 'pipeline' | 'scripts';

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
  const [activeTab, setActiveTab] = useState<TabId>('overview');
  const [sidebarOpen, setSidebarOpen] = useState(true);
  const [mobileMenuOpen, setMobileMenuOpen] = useState(false);
  const [dnsGroupOpen, setDnsGroupOpen] = useState(true);

  const [status, setStatus] = useState<ServerStatus | null>(null);
  const [pipeline, setPipeline] = useState<PipelineNode[]>([]);
  const [scripts, setScripts] = useState<string[]>([]);
  const [loading, setLoading] = useState(true);
  const [apiError, setApiError] = useState<string | null>(null);

  const [selectedScriptName, setSelectedScriptName] = useState<string>('DomainFilterScript.cs');
  const [code, setCode] = useState(DEFAULT_SCRIPT_TEMPLATE);
  const [compiling, setCompiling] = useState(false);
  const [compileResult, setCompileResult] = useState<CompileResult | null>(null);

  const fetchAll = useCallback(async () => {
    setLoading(true);
    setApiError(null);
    try {
      const [statusRes, pipelineRes, scriptsRes] = await Promise.all([
        fetch('/api/status'),
        fetch('/api/pipeline'),
        fetch('/api/scripts'),
      ]);

      if (!statusRes.ok || !pipelineRes.ok || !scriptsRes.ok) {
        throw new Error('Backend API returned a non-OK status.');
      }

      const [statusData, pipelineData, scriptsData] = await Promise.all([
        statusRes.json() as Promise<ServerStatus>,
        pipelineRes.json() as Promise<PipelineNode[]>,
        scriptsRes.json() as Promise<string[]>,
      ]);

      setStatus(statusData);
      setPipeline(pipelineData);
      setScripts(scriptsData);
    } catch (err) {
      setApiError(err instanceof Error ? err.message : 'Unable to reach Mendako API');
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void fetchAll();
  }, [fetchAll]);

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
    overview: 'Overview',
    pipeline: 'Pipeline',
    scripts: 'Scripts',
  };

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
              <span className="font-mono text-xs font-semibold tracking-wider text-white">
                MENDAKO
              </span>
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
            onClick={() => selectTab('overview')}
            className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
              activeTab === 'overview'
                ? 'bg-white text-black'
                : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
            }`}
          >
            <LayoutDashboard className="h-4 w-4 shrink-0" />
            {sidebarOpen && <span>Overview</span>}
          </button>

          {/* Dropdown Group: DNS Engine */}
          <div className="pt-2">
            {sidebarOpen ? (
              <button
                type="button"
                onClick={() => setDnsGroupOpen((v) => !v)}
                className="flex w-full items-center justify-between px-2.5 py-1.5 text-[11px] font-medium uppercase tracking-wider text-zinc-500 hover:text-zinc-300"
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
                  {sidebarOpen && (
                    <span className="flex flex-1 items-center justify-between">
                      <span>Pipeline</span>
                      <span className="font-mono text-[10px] opacity-70">{pipeline.length}</span>
                    </span>
                  )}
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
                  {sidebarOpen && (
                    <span className="flex flex-1 items-center justify-between">
                      <span>Scripts</span>
                      <span className="font-mono text-[10px] opacity-70">{scripts.length}</span>
                    </span>
                  )}
                </button>
              </div>
            )}
          </div>
        </nav>

        {/* Sidebar Footer */}
        <div className="border-t border-[#2b2b2b] p-3">
          <div className="flex items-center gap-2 font-mono text-[11px] text-zinc-400">
            <span
              className={`h-2 w-2 shrink-0 rounded-full ${
                status ? 'bg-white' : 'border border-zinc-500 bg-transparent'
              }`}
            />
            {sidebarOpen && (
              <span className="truncate">
                {status ? status.status.toUpperCase() : loading ? 'CONNECTING' : 'OFFLINE'}
              </span>
            )}
          </div>
        </div>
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
            <h1 className="text-xs font-medium uppercase tracking-wider text-white">
              {tabTitle[activeTab]}
            </h1>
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

        {/* OVERVIEW & PIPELINE */}
        {activeTab !== 'scripts' && (
          <main className="flex-1 overflow-y-auto bg-[#1e1e1e] p-6">
            {apiError && (
              <div className="mb-6 rounded border border-[#3c3c3c] bg-[#181818] px-4 py-3 font-mono text-xs text-zinc-300">
                API unreachable: {apiError}
              </div>
            )}

            {activeTab === 'overview' && (
              <div className="space-y-6">
                <div className="grid grid-cols-1 gap-4 sm:grid-cols-3">
                  <div className="rounded border border-[#2b2b2b] bg-[#181818] p-5">
                    <div className="text-[11px] font-medium uppercase tracking-wider text-zinc-500">
                      Service Status
                    </div>
                    <div className="mt-2 font-mono text-2xl font-semibold text-white">
                      {status ? status.status.toUpperCase() : 'OFFLINE'}
                    </div>
                  </div>

                  <div className="rounded border border-[#2b2b2b] bg-[#181818] p-5">
                    <div className="text-[11px] font-medium uppercase tracking-wider text-zinc-500">
                      Pipeline Nodes
                    </div>
                    <div className="mt-2 font-mono text-2xl font-semibold text-white">
                      {status?.pipelineNodeCount ?? pipeline.length}
                    </div>
                  </div>

                  <div className="rounded border border-[#2b2b2b] bg-[#181818] p-5">
                    <div className="text-[11px] font-medium uppercase tracking-wider text-zinc-500">
                      Discovered Scripts
                    </div>
                    <div className="mt-2 font-mono text-2xl font-semibold text-white">
                      {status?.discoveredScriptCount ?? scripts.length}
                    </div>
                  </div>
                </div>

                <div className="rounded border border-[#2b2b2b] bg-[#181818] p-5">
                  <div className="text-xs font-medium uppercase tracking-wider text-zinc-400">
                    Active Listeners
                  </div>
                  <div className="mt-3 flex flex-wrap gap-2">
                    {(status?.transports ?? ['UDP :53', 'TCP :53', 'DoH /dns-query']).map((t) => (
                      <span
                        key={t}
                        className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-1 font-mono text-xs text-white"
                      >
                        {t}
                      </span>
                    ))}
                  </div>
                </div>
              </div>
            )}

            {activeTab === 'pipeline' && (
              <div className="space-y-4">
                {pipeline.length === 0 ? (
                  <div className="rounded border border-dashed border-[#3c3c3c] p-8 text-center font-mono text-xs text-zinc-500">
                    No pipeline nodes loaded.
                  </div>
                ) : (
                  pipeline.map((node, index) => (
                    <div
                      key={node.id}
                      className="rounded border border-[#2b2b2b] bg-[#181818] p-5"
                    >
                      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#2b2b2b] pb-3">
                        <div>
                          <div className="font-mono text-sm font-semibold text-white">
                            #{index + 1} {node.name.split('.').pop()}
                          </div>
                          <div className="font-mono text-xs text-zinc-500">{node.name}</div>
                        </div>
                        <span className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-0.5 font-mono text-[11px] text-zinc-400">
                          {node.id}
                        </span>
                      </div>

                      {node.properties.length > 0 && (
                        <div className="mt-4 grid grid-cols-1 gap-2 sm:grid-cols-2">
                          {node.properties.map((prop) => (
                            <div
                              key={prop.key}
                              className="flex items-center justify-between rounded border border-[#2b2b2b] bg-[#1e1e1e] px-3 py-2 text-xs"
                            >
                              <span className="text-zinc-400" title={prop.description}>
                                {prop.label}
                              </span>
                              <code className="font-mono text-white">{prop.value ?? 'null'}</code>
                            </div>
                          ))}
                        </div>
                      )}
                    </div>
                  ))
                )}
              </div>
            )}
          </main>
        )}

        {/* TAB: SCRIPTS (VS Code + Monaco Editor layout) */}
        {activeTab === 'scripts' && (
          <div className="flex min-h-0 flex-1 bg-[#1e1e1e]">
            {/* Explorer Pane */}
            <div className="hidden w-60 shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] md:flex">
              <div className="flex items-center justify-between border-b border-[#2b2b2b] px-3 py-2">
                <span className="text-[11px] font-medium uppercase tracking-wider text-zinc-400">
                  Scripts
                </span>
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
                  className="flex w-full items-center gap-2 bg-[#2a2d2e] px-3 py-1.5 text-left font-mono text-xs text-white"
                >
                  <FileCode2 className="h-3.5 w-3.5 shrink-0 text-zinc-300" />
                  <span className="truncate">{selectedScriptName}</span>
                </button>

                <div className="mt-3 px-3 pb-1 text-[10px] font-medium uppercase tracking-wider text-zinc-500">
                  Loaded Types ({scripts.length})
                </div>

                {scripts.map((script) => (
                  <div
                    key={script}
                    title={script}
                    className="flex items-center gap-2 px-3 py-1.5 font-mono text-xs text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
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
                <div className="flex h-full items-center border-r border-[#2b2b2b] border-t-2 border-t-white bg-[#1e1e1e] px-3 font-mono text-xs text-white">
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
                <div className="mb-2 flex items-center gap-2 text-[11px] font-medium uppercase tracking-wider text-zinc-400">
                  <Terminal className="h-3.5 w-3.5" />
                  Output
                </div>

                {!compileResult ? (
                  <div className="font-mono text-xs text-zinc-500">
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
      </div>
    </div>
  );
}
