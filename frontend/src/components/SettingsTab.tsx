import type { EdgeKind, FrontendSettings } from '../settings/storage';

interface SettingsTabProps {
  settings: FrontendSettings;
  onChange: (next: FrontendSettings) => void;
}

const EDGE_OPTIONS: { value: EdgeKind; label: string; description: string }[] = [
  { value: 'smoothstep', label: 'Smoothstep', description: 'Rounded orthogonal lines' },
  { value: 'default', label: 'Bezier', description: 'Curved bezier lines' },
  { value: 'step', label: 'Step', description: 'Sharp 90-degree orthogonal lines' },
  { value: 'straight', label: 'Straight', description: 'Direct straight lines' },
];

export function SettingsTab({ settings, onChange }: SettingsTabProps) {
  return (
    <main className="flex-1 overflow-y-auto bg-[#1e1e1e] p-6">
      <div className="max-w-xl space-y-6">
        <div className="rounded border border-[#2b2b2b] bg-[#181818] p-5">
          <div className="text-sm font-medium text-white">Pipeline Graph</div>
          <p className="mt-1 text-xs text-zinc-400">
            Stored locally in your browser (localStorage).
          </p>

          <div className="mt-5 space-y-4">
            <div>
              <label className="block text-xs font-medium text-zinc-300">Edge Style</label>
              <div className="mt-2 grid grid-cols-1 gap-2 sm:grid-cols-2">
                {EDGE_OPTIONS.map((opt) => {
                  const active = settings.edgeType === opt.value;
                  return (
                    <button
                      key={opt.value}
                      type="button"
                      onClick={() => onChange({ ...settings, edgeType: opt.value })}
                      className={`rounded border px-3 py-2.5 text-left transition ${
                        active
                          ? 'border-white bg-white text-black'
                          : 'border-[#2b2b2b] bg-[#1e1e1e] text-zinc-300 hover:border-zinc-500'
                      }`}
                    >
                      <div className="text-xs font-medium">{opt.label}</div>
                      <div
                        className={`mt-0.5 text-[11px] ${
                          active ? 'text-zinc-700' : 'text-zinc-500'
                        }`}
                      >
                        {opt.description}
                      </div>
                    </button>
                  );
                })}
              </div>
            </div>

            <div className="flex items-center justify-between border-t border-[#2b2b2b] pt-4">
              <div>
                <div className="text-xs font-medium text-zinc-300">Animated Edges</div>
                <div className="text-[11px] text-zinc-500">
                  Show animated flow direction on pipeline links
                </div>
              </div>
              <button
                type="button"
                onClick={() => onChange({ ...settings, animatedEdges: !settings.animatedEdges })}
                className={`rounded border px-3 py-1 text-xs font-medium transition ${
                  settings.animatedEdges
                    ? 'border-white bg-white text-black'
                    : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400'
                }`}
              >
                {settings.animatedEdges ? 'On' : 'Off'}
              </button>
            </div>
          </div>
        </div>
      </div>
    </main>
  );
}
