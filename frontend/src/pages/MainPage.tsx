import type { ServiceStatus } from '../api/client';

interface MainPageProps {
  status: ServiceStatus | null;
}

export function MainPage({ status }: MainPageProps) {
  return (
    <main className="min-h-0 flex-1 overflow-y-auto bg-[#1e1e1e] p-6">
      <div className="mx-auto max-w-3xl space-y-6">
        <section className="rounded border border-[#2b2b2b] bg-[#181818] p-6">
          <h2 className="text-base font-medium text-white">Service overview</h2>
          <p className="mt-1 text-xs text-zinc-400">
            Current state of the Mendako DNS server and active pipeline.
          </p>

          {!status ? (
            <div className="mt-5 text-xs text-zinc-500">
              Status unavailable while backend is offline.
            </div>
          ) : (
            <div className="mt-5 space-y-3 text-xs">
              <div className="flex items-center justify-between border-b border-[#2b2b2b] pb-2.5">
                <span className="text-zinc-400">Service</span>
                <span className="font-mono text-white">{status.service}</span>
              </div>
              <div className="flex items-center justify-between border-b border-[#2b2b2b] pb-2.5">
                <span className="text-zinc-400">Status</span>
                <span className="font-mono text-[#68b67b]">{status.status}</span>
              </div>
              <div className="flex items-center justify-between border-b border-[#2b2b2b] pb-2.5">
                <span className="text-zinc-400">Pipeline nodes</span>
                <span className="font-mono text-white">{status.pipelineNodeCount}</span>
              </div>
              <div className="flex items-center justify-between border-b border-[#2b2b2b] pb-2.5">
                <span className="text-zinc-400">Discovered scripts</span>
                <span className="font-mono text-white">{status.discoveredScriptCount}</span>
              </div>
              <div className="flex items-center justify-between">
                <span className="text-zinc-400">Transports</span>
                <span className="font-mono text-zinc-200">
                  {status.transports.join(' · ')}
                </span>
              </div>
            </div>
          )}
        </section>
      </div>
    </main>
  );
}
