import { useCallback, useEffect, useState } from 'react';
import {
  ChevronDown,
  ChevronRight,
  Code2,
  Cpu,
  Layers,
  LayoutDashboard,
  Menu,
  PanelLeftClose,
  PanelLeftOpen,
  Play,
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

type TabId = 'overview' | 'pipeline' | 'scripts' | 'compiler';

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
  const [openGroups, setOpenGroups] = useState<{ dns: boolean; studio: boolean }>({
    dns: true,
    studio: true,
  });

  const [status, setStatus] = useState<ServerStatus | null>(null);
  const [pipeline, setPipeline] = useState<PipelineNode[]>([]);
  const [scripts, setScripts] = useState<string[]>([]);
  const [loading, setLoading] = useState(true);
  const [apiError, setApiError] = useState<string | null>(null);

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

  const toggleGroup = (group: 'dns' | 'studio') => {
    setOpenGroups((prev) => ({ ...prev, [group]: !prev[group] }));
  };

  const tabTitle: Record<TabId, string> = {
    overview: 'Overview',
    pipeline: 'Request Pipeline',
    scripts: 'Script Registry',
    compiler: 'Roslyn Compiler',
  };

  return (
    <div className="flex min-h-screen bg-black text-white">
      {/* Mobile backdrop */}
      {mobileMenuOpen && (
        <div
          className="fixed inset-0 z-30 bg-black/80 lg:hidden"
          onClick={() => setMobileMenuOpen(false)}
        />
      )}

      {/* Left Sidebar */}
      <aside
        className={`fixed inset-y-0 left-0 z-40 flex flex-col border-r border-zinc-800 bg-zinc-950 transition-all duration-150 lg:static ${
          mobileMenuOpen ? 'translate-x-0' : '-translate-x-full lg:translate-x-0'
        } ${sidebarOpen ? 'w-64' : 'w-16'}`}
      >
        {/* Brand */}
        <div className="flex h-14 items-center justify-between border-b border-zinc-800 px-3.5">
          {sidebarOpen && (
            <div className="flex items-center gap-2.5">
              <div className="flex h-7 w-7 items-center justify-center rounded border border-zinc-700 bg-white text-black">
                <Server className="h-3.5 w-3.5" />
              </div>
              <span className="font-mono text-sm font-semibold tracking-wider text-white">
                MENDAKO
              </span>
            </div>
          )}
          <button
            type="button"
            onClick={() => setSidebarOpen((v) => !v)}
            className="hidden rounded p-1.5 text-zinc-400 transition hover:bg-zinc-900 hover:text-white lg:inline-flex"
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
        <nav className="flex-1 space-y-1 overflow-y-auto p-2.5">
          <button
            type="button"
            onClick={() => selectTab('overview')}
            className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
              activeTab === 'overview'
                ? 'bg-white text-black'
                : 'text-zinc-400 hover:bg-zinc-900 hover:text-white'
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
                onClick={() => toggleGroup('dns')}
                className="flex w-full items-center justify-between px-2.5 py-1.5 text-[11px] font-medium uppercase tracking-wider text-zinc-500 hover:text-zinc-300"
              >
                <span>DNS Engine</span>
                {openGroups.dns ? (
                  <ChevronDown className="h-3.5 w-3.5" />
                ) : (
                  <ChevronRight className="h-3.5 w-3.5" />
                )}
              </button>
            ) : (
              <div className="my-2 border-t border-zinc-800" />
            )}

            {(openGroups.dns || !sidebarOpen) && (
              <div className="mt-0.5 space-y-1">
                <button
                  type="button"
                  onClick={() => selectTab('pipeline')}
                  className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
                    activeTab === 'pipeline'
                      ? 'bg-white text-black'
                      : 'text-zinc-400 hover:bg-zinc-900 hover:text-white'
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
                      : 'text-zinc-400 hover:bg-zinc-900 hover:text-white'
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

          {/* Dropdown Group: Studio */}
          <div className="pt-2">
            {sidebarOpen ? (
              <button
                type="button"
                onClick={() => toggleGroup('studio')}
                className="flex w-full items-center justify-between px-2.5 py-1.5 text-[11px] font-medium uppercase tracking-wider text-zinc-500 hover:text-zinc-300"
              >
                <span>Studio</span>
                {openGroups.studio ? (
                  <ChevronDown className="h-3.5 w-3.5" />
                ) : (
                  <ChevronRight className="h-3.5 w-3.5" />
                )}
              </button>
            ) : (
              <div className="my-2 border-t border-zinc-800" />
            )}

            {(openGroups.studio || !sidebarOpen) && (
              <div className="mt-0.5 space-y-1">
                <button
                  type="button"
                  onClick={() => selectTab('compiler')}
                  className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
                    activeTab === 'compiler'
                      ? 'bg-white text-black'
                      : 'text-zinc-400 hover:bg-zinc-900 hover:text-white'
                  }`}
                >
                  <Terminal className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>Roslyn Compiler</span>}
                </button>
              </div>
            )}
          </div>
        </nav>

        {/* Sidebar Footer */}
        <div className="border-t border-zinc-800 p-3">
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
      <div className="flex min-w-0 flex-1 flex-col">
        {/* Top Bar */}
        <header className="flex h-14 items-center justify-between border-b border-zinc-800 bg-zinc-950 px-5">
          <div className="flex items-center gap-3">
            <button
              type="button"
              onClick={() => setMobileMenuOpen(true)}
              className="rounded p-1.5 text-zinc-400 hover:bg-zinc-900 hover:text-white lg:hidden"
            >
              <Menu className="h-4 w-4" />
            </button>
            <h1 className="text-sm font-medium text-white">{tabTitle[activeTab]}</h1>
          </div>

          <button
            type="button"
            onClick={() => void fetchAll()}
            disabled={loading}
            className="inline-flex items-center gap-1.5 rounded border border-zinc-700 bg-black px-3 py-1.5 text-xs font-medium text-white transition hover:border-white disabled:opacity-50"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} />
            Refresh
          </button>
        </header>

        <main className="flex-1 p-6">
          {apiError && (
            <div className="mb-6 rounded border border-zinc-700 bg-zinc-950 px-4 py-3 font-mono text-xs text-zinc-300">
              API unreachable: {apiError}
            </div>
          )}

          {/* TAB: OVERVIEW */}
          {activeTab === 'overview' && (
            <div className="space-y-6">
              <div className="grid grid-cols-1 gap-4 sm:grid-cols-3">
                <div className="rounded border border-zinc-800 bg-zinc-950 p-5">
                  <div className="text-[11px] font-medium uppercase tracking-wider text-zinc-500">
                    Service Status
                  </div>
                  <div className="mt-2 font-mono text-2xl font-semibold text-white">
                    {status ? status.status.toUpperCase() : 'OFFLINE'}
                  </div>
                </div>

                <div className="rounded border border-zinc-800 bg-zinc-950 p-5">
                  <div className="text-[11px] font-medium uppercase tracking-wider text-zinc-500">
                    Pipeline Nodes
                  </div>
                  <div className="mt-2 font-mono text-2xl font-semibold text-white">
                    {status?.pipelineNodeCount ?? pipeline.length}
                  </div>
                </div>

                <div className="rounded border border-zinc-800 bg-zinc-950 p-5">
                  <div className="text-[11px] font-medium uppercase tracking-wider text-zinc-500">
                    Discovered Scripts
                  </div>
                  <div className="mt-2 font-mono text-2xl font-semibold text-white">
                    {status?.discoveredScriptCount ?? scripts.length}
                  </div>
                </div>
              </div>

              <div className="rounded border border-zinc-800 bg-zinc-950 p-5">
                <div className="text-xs font-medium uppercase tracking-wider text-zinc-400">
                  Active Listeners
                </div>
                <div className="mt-3 flex flex-wrap gap-2">
                  {(status?.transports ?? ['UDP :53', 'TCP :53', 'DoH /dns-query']).map((t) => (
                    <span
                      key={t}
                      className="rounded border border-zinc-700 bg-black px-3 py-1 font-mono text-xs text-white"
                    >
                      {t}
                    </span>
                  ))}
                </div>
              </div>
            </div>
          )}

          {/* TAB: PIPELINE */}
          {activeTab === 'pipeline' && (
            <div className="space-y-4">
              {pipeline.length === 0 ? (
                <div className="rounded border border-dashed border-zinc-800 p-8 text-center font-mono text-xs text-zinc-500">
                  No pipeline nodes loaded.
                </div>
              ) : (
                pipeline.map((node, index) => (
                  <div
                    key={node.id}
                    className="rounded border border-zinc-800 bg-zinc-950 p-5"
                  >
                    <div className="flex flex-wrap items-center justify-between gap-2 border-b border-zinc-800 pb-3">
                      <div>
                        <div className="font-mono text-sm font-semibold text-white">
                          #{index + 1} {node.name.split('.').pop()}
                        </div>
                        <div className="font-mono text-xs text-zinc-500">{node.name}</div>
                      </div>
                      <span className="rounded border border-zinc-800 bg-black px-2 py-0.5 font-mono text-[11px] text-zinc-400">
                        {node.id}
                      </span>
                    </div>

                    {node.properties.length > 0 && (
                      <div className="mt-4 grid grid-cols-1 gap-2 sm:grid-cols-2">
                        {node.properties.map((prop) => (
                          <div
                            key={prop.key}
                            className="flex items-center justify-between rounded border border-zinc-800 bg-black px-3 py-2 text-xs"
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

          {/* TAB: SCRIPTS */}
          {activeTab === 'scripts' && (
            <div className="rounded border border-zinc-800 bg-zinc-950">
              <div className="flex items-center justify-between border-b border-zinc-800 px-4 py-3">
                <div className="flex items-center gap-2 text-xs font-medium text-white">
                  <Cpu className="h-4 w-4 text-zinc-400" />
                  Registered DnsScript Types
                </div>
                <span className="font-mono text-xs text-zinc-500">{scripts.length}</span>
              </div>
              <div className="divide-y divide-zinc-800">
                {scripts.length === 0 ? (
                  <div className="p-6 font-mono text-xs text-zinc-500">
                    No DnsScript types discovered.
                  </div>
                ) : (
                  scripts.map((script) => (
                    <div key={script} className="px-4 py-3">
                      <div className="font-mono text-xs font-medium text-white">
                        {script.split('.').pop()}
                      </div>
                      <div className="font-mono text-[11px] text-zinc-500">{script}</div>
                    </div>
                  ))
                )}
              </div>
            </div>
          )}

          {/* TAB: COMPILER */}
          {activeTab === 'compiler' && (
            <div className="space-y-4">
              <div className="flex items-center justify-between">
                <span className="font-mono text-xs text-zinc-400">
                  Target base class: <code className="text-white">DnsScript</code>
                </span>
                <button
                  type="button"
                  onClick={() => void handleCompile()}
                  disabled={compiling}
                  className="inline-flex items-center gap-1.5 rounded bg-white px-4 py-1.5 text-xs font-semibold text-black transition hover:bg-zinc-200 disabled:opacity-50"
                >
                  <Play className="h-3.5 w-3.5" />
                  {compiling ? 'Compiling...' : 'Compile & Load'}
                </button>
              </div>

              <textarea
                value={code}
                onChange={(e) => setCode(e.target.value)}
                spellCheck={false}
                rows={18}
                className="w-full rounded border border-zinc-800 bg-zinc-950 p-4 font-mono text-xs leading-relaxed text-white focus:border-white focus:outline-none"
              />

              {compileResult && (
                <div className="rounded border border-zinc-700 bg-zinc-950 p-4 font-mono text-xs">
                  {compileResult.success ? (
                    <div>
                      <div className="font-semibold text-white">
                        Compiled &amp; loaded into AppDomain:
                      </div>
                      <div className="mt-1 text-zinc-300">
                        {compileResult.compiledTypes?.join(', ') || 'No DnsScript types found'}
                      </div>
                    </div>
                  ) : (
                    <pre className="whitespace-pre-wrap break-words text-zinc-300">
                      {compileResult.error}
                    </pre>
                  )}
                </div>
              )}
            </div>
          )}
        </main>
      </div>
    </div>
  );
}
