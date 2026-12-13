import { useState } from 'react';
import Editor from '@monaco-editor/react';
import { Code2, FileCode2, Play, Plus, Terminal } from 'lucide-react';
import { api, type CompileResult } from '../api/client';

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
  const [selectedScriptName, setSelectedScriptName] = useState('DomainFilterScript.cs');
  const [code, setCode] = useState(DEFAULT_SCRIPT_TEMPLATE);
  const [compiling, setCompiling] = useState(false);
  const [compileResult, setCompileResult] = useState<CompileResult | null>(null);

  const resetToTemplate = () => {
    setSelectedScriptName('NewDnsScript.cs');
    setCode(DEFAULT_SCRIPT_TEMPLATE);
    setCompileResult(null);
  };

  const handleCompile = async () => {
    setCompiling(true);
    setCompileResult(null);
    try {
      const data = await api.compileScript(code);
      setCompileResult(data);
      if (data.success) {
        await onCompiled();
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
    <div className="flex min-h-0 flex-1 bg-[#1e1e1e]">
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

      <div className="flex min-w-0 flex-1 flex-col">
        <div className="flex h-9 shrink-0 items-center justify-between border-b border-[#2b2b2b] bg-[#181818] pr-3">
          <div className="flex h-full items-center border-r border-[#2b2b2b] border-t-2 border-t-white bg-[#1e1e1e] px-3 text-xs text-white">
            <FileCode2 className="mr-2 h-3.5 w-3.5 text-zinc-400" />
            {selectedScriptName}
          </div>

          <button
            type="button"
            onClick={() => void handleCompile()}
            disabled={compiling}
            className="inline-flex items-center gap-1.5 rounded bg-[var(--accent)] px-3 py-1 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
          >
            <Play className="h-3 w-3" />
            {compiling ? 'Compiling...' : 'Compile & Load'}
          </button>
        </div>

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
  );
}
