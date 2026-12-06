import { useCallback, useEffect, useState } from 'react';
import {
  Activity,
  ArrowRight,
  Code2,
  Cpu,
  Layers,
  Play,
  RefreshCw,
  Server,
  Terminal,
  AlertTriangle,
  CheckCircle2,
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

  return (
    <div className="min-h-screen bg-[#0B0D10] text-[#E6EDF3]">
      {/* Top Bar */}
      <header className="border-b border-[#1E242C] bg-[#0E1116]">
        <div className="mx-auto flex max-w-7xl flex-wrap items-center justify-between gap-4 px-6 py-3.5">
          <div className="flex items-center gap-3">
            <div className="flex h-8 w-8 items-center justify-center rounded border border-emerald-500/30 bg-emerald-500/10 text-emerald-400">
              <Server className="h-4 w-4" />
            </div>
            <div>
              <div className="flex items-center gap-2">
                <span className="font-mono text-sm font-semibold tracking-tight text-white">
                  MENDAKO
                </span>
                <span className="rounded border border-[#28303B] bg-[#161B22] px-1.5 py-0.5 font-mono text-[10px] uppercase tracking-wider text-zinc-400">
                  net11.0
                </span>
              </div>
              <p className="text-xs text-zinc-500">Programmable DNS &amp; Roslyn Script Pipeline</p>
            </div>
          </div>

          <div className="flex items-center gap-3">
            {status ? (
              <div className="flex items-center gap-2 rounded border border-emerald-500/25 bg-emerald-500/10 px-2.5 py-1 font-mono text-xs text-emerald-400">
                <span className="h-1.5 w-1.5 rounded-full bg-emerald-400" />
                {status.status.toUpperCase()}
              </div>
            ) : (
              <div className="flex items-center gap-2 rounded border border-amber-500/25 bg-amber-500/10 px-2.5 py-1 font-mono text-xs text-amber-300">
                <span className="h-1.5 w-1.5 rounded-full bg-amber-400" />
                {loading ? 'CONNECTING' : 'OFFLINE'}
              </div>
            )}

            <button
              type="button"
              onClick={() => void fetchAll()}
              disabled={loading}
              className="inline-flex items-center gap-1.5 rounded border border-[#28303B] bg-[#161B22] px-3 py-1.5 text-xs font-medium text-zinc-200 transition hover:border-zinc-500 hover:bg-[#1C222B] disabled:opacity-50"
            >
              <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} />
              Sync
            </button>
          </div>
        </div>
      </header>

      <main className="mx-auto max-w-7xl space-y-6 px-6 py-6">
        {apiError && (
          <div className="flex items-center justify-between rounded border border-amber-500/30 bg-amber-500/10 px-4 py-3 text-xs text-amber-200">
            <div className="flex items-center gap-2.5">
              <AlertTriangle className="h-4 w-4 shrink-0 text-amber-400" />
              <span>
                API unreachable ({apiError}). Start the Mendako backend to inspect live pipeline state and compile scripts.
              </span>
            </div>
            <code className="hidden rounded bg-black/30 px-2 py-0.5 font-mono text-[11px] text-amber-300 sm:inline">
              /api/status
            </code>
          </div>
        )}

        {/* Metrics Strip */}
        <section className="grid grid-cols-1 gap-3 sm:grid-cols-3">
          <div className="rounded border border-[#1E242C] bg-[#111419] p-4">
            <div className="flex items-center justify-between text-xs text-zinc-500">
              <span>LISTENERS</span>
              <Activity className="h-3.5 w-3.5 text-zinc-500" />
            </div>
            <div className="mt-2 flex flex-wrap gap-1.5">
              {(status?.transports ?? ['UDP :53', 'TCP :53', 'DoH /dns-query']).map((t) => (
                <span
                  key={t}
                  className="rounded border border-[#262E38] bg-[#171C24] px-2 py-0.5 font-mono text-xs text-zinc-200"
                >
                  {t}
                </span>
              ))}
            </div>
          </div>

          <div className="rounded border border-[#1E242C] bg-[#111419] p-4">
            <div className="flex items-center justify-between text-xs text-zinc-500">
              <span>PIPELINE NODES</span>
              <Layers className="h-3.5 w-3.5 text-zinc-500" />
            </div>
            <div className="mt-2 font-mono text-2xl font-semibold text-white">
              {status?.pipelineNodeCount ?? pipeline.length}
            </div>
          </div>

          <div className="rounded border border-[#1E242C] bg-[#111419] p-4">
            <div className="flex items-center justify-between text-xs text-zinc-500">
              <span>DISCOVERED DNSSCRIPTS</span>
              <Cpu className="h-3.5 w-3.5 text-zinc-500" />
            </div>
            <div className="mt-2 font-mono text-2xl font-semibold text-white">
              {status?.discoveredScriptCount ?? scripts.length}
            </div>
          </div>
        </section>

        {/* Active Pipeline */}
        <section className="rounded border border-[#1E242C] bg-[#111419]">
          <div className="flex items-center justify-between border-b border-[#1E242C] px-4 py-3">
            <div className="flex items-center gap-2">
              <Layers className="h-4 w-4 text-emerald-400" />
              <h2 className="text-sm font-medium text-white">Active Request Pipeline</h2>
            </div>
            <span className="font-mono text-xs text-zinc-500">DnsScript chain</span>
          </div>

          <div className="p-4">
            {pipeline.length === 0 ? (
              <div className="rounded border border-dashed border-[#262E38] px-4 py-6 text-center font-mono text-xs text-zinc-500">
                No pipeline nodes loaded.
              </div>
            ) : (
              <div className="flex flex-col gap-3 lg:flex-row lg:items-stretch">
                {pipeline.map((node, index) => (
                  <div key={node.id} className="flex flex-1 flex-col gap-3 lg:flex-row lg:items-center">
                    <div className="flex-1 rounded border border-[#242B35] bg-[#0E1116] p-4">
                      <div className="flex items-start justify-between gap-2">
                        <div>
                          <div className="font-mono text-xs font-semibold text-emerald-400">
                            #{index + 1} {node.name.split('.').pop()}
                          </div>
                          <div className="mt-0.5 font-mono text-[11px] text-zinc-500">
                            {node.name}
                          </div>
                        </div>
                        <span className="rounded bg-[#171C24] px-1.5 py-0.5 font-mono text-[10px] text-zinc-400">
                          {node.id.slice(0, 8)}
                        </span>
                      </div>

                      {node.properties.length > 0 && (
                        <div className="mt-3 space-y-1.5 border-t border-[#1E242C] pt-3">
                          {node.properties.map((prop) => (
                            <div
                              key={prop.key}
                              className="flex items-center justify-between gap-3 text-xs"
                            >
                              <span className="text-zinc-400" title={prop.description}>
                                {prop.label}
                              </span>
                              <code className="truncate rounded bg-[#161B22] px-1.5 py-0.5 font-mono text-[11px] text-zinc-200">
                                {prop.value ?? 'null'}
                              </code>
                            </div>
                          ))}
                        </div>
                      )}
                    </div>

                    {index < pipeline.length - 1 && (
                      <div className="flex justify-center text-zinc-600">
                        <ArrowRight className="h-4 w-4 rotate-90 lg:rotate-0" />
                      </div>
                    )}
                  </div>
                ))}
              </div>
            )}
          </div>
        </section>

        {/* Bottom Grid: Script Registry + Roslyn Studio */}
        <section className="grid grid-cols-1 gap-6 lg:grid-cols-12">
          {/* Registry */}
          <div className="rounded border border-[#1E242C] bg-[#111419] lg:col-span-4">
            <div className="flex items-center justify-between border-b border-[#1E242C] px-4 py-3">
              <div className="flex items-center gap-2">
                <Code2 className="h-4 w-4 text-zinc-400" />
                <h2 className="text-sm font-medium text-white">Script Registry</h2>
              </div>
              <span className="font-mono text-xs text-zinc-500">{scripts.length}</span>
            </div>
            <div className="divide-y divide-[#1E242C]">
              {scripts.length === 0 ? (
                <div className="px-4 py-6 font-mono text-xs text-zinc-500">
                  No DnsScript types discovered yet.
                </div>
              ) : (
                scripts.map((script) => (
                  <div key={script} className="px-4 py-2.5">
                    <div className="font-mono text-xs text-zinc-200">
                      {script.split('.').pop()}
                    </div>
                    <div className="truncate font-mono text-[11px] text-zinc-500">{script}</div>
                  </div>
                ))
              )}
            </div>
          </div>

          {/* Roslyn Compiler Studio */}
          <div className="rounded border border-[#1E242C] bg-[#111419] lg:col-span-8">
            <div className="flex items-center justify-between border-b border-[#1E242C] px-4 py-3">
              <div className="flex items-center gap-2">
                <Terminal className="h-4 w-4 text-emerald-400" />
                <h2 className="text-sm font-medium text-white">Roslyn Script Compiler</h2>
              </div>
              <button
                type="button"
                onClick={() => void handleCompile()}
                disabled={compiling}
                className="inline-flex items-center gap-1.5 rounded bg-emerald-600 px-3 py-1.5 text-xs font-medium text-white transition hover:bg-emerald-500 disabled:opacity-50"
              >
                <Play className="h-3.5 w-3.5" />
                {compiling ? 'Compiling...' : 'Compile & Load'}
              </button>
            </div>

            <div className="p-4 space-y-3">
              <textarea
                value={code}
                onChange={(e) => setCode(e.target.value)}
                spellCheck={false}
                rows={16}
                className="w-full rounded border border-[#242B35] bg-[#0B0D10] p-3 font-mono text-xs leading-relaxed text-zinc-200 focus:border-emerald-500/60 focus:outline-none"
              />

              {compileResult && (
                <div
                  className={`rounded border px-3.5 py-2.5 font-mono text-xs ${
                    compileResult.success
                      ? 'border-emerald-500/30 bg-emerald-500/10 text-emerald-300'
                      : 'border-red-500/30 bg-red-500/10 text-red-300'
                  }`}
                >
                  {compileResult.success ? (
                    <div className="flex items-start gap-2">
                      <CheckCircle2 className="mt-0.5 h-4 w-4 shrink-0 text-emerald-400" />
                      <div>
                        <div>Compiled and loaded into AppDomain:</div>
                        <div className="mt-1 text-emerald-200">
                          {compileResult.compiledTypes?.join(', ') || 'No DnsScript types found'}
                        </div>
                      </div>
                    </div>
                  ) : (
                    <pre className="whitespace-pre-wrap break-words">{compileResult.error}</pre>
                  )}
                </div>
              )}
            </div>
          </div>
        </section>
      </main>
    </div>
  );
}
