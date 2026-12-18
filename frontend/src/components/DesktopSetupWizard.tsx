import { useEffect, useState, type FormEvent } from 'react';
import { useNavigate } from 'react-router-dom';
import {
  ArrowRight,
  Check,
  CheckCircle2,
  Laptop,
  Network,
  Radio,
  Server,
  ShieldCheck,
} from 'lucide-react';
import { api, type DesktopStatusDto } from '../api/client';

interface DesktopSetupWizardProps {
  desktopStatus: DesktopStatusDto | null;
  onCompleted: (next: DesktopStatusDto) => Promise<void>;
}

const UPSTREAM_PRESETS: Array<{ id: string; label: string; subtitle: string; servers: string[] }> = [
  {
    id: 'cloudflare',
    label: 'Cloudflare Encrypted',
    subtitle: 'DoT + DoH (1.1.1.1, cloudflare-dns.com)',
    servers: ['tls://1.1.1.1', 'https://cloudflare-dns.com/dns-query'],
  },
  {
    id: 'google',
    label: 'Google Public DNS',
    subtitle: 'DoT + DoH (8.8.8.8, dns.google)',
    servers: ['tls://8.8.8.8', 'https://dns.google/dns-query'],
  },
  {
    id: 'quad9',
    label: 'Quad9 Security',
    subtitle: 'Malware-blocking DoT + DoH (9.9.9.9)',
    servers: ['tls://9.9.9.9', 'https://dns.quad9.net/dns-query'],
  },
  {
    id: 'plain',
    label: 'Fast Direct UDP',
    subtitle: 'Unencrypted low-latency UDP (1.1.1.1, 8.8.8.8)',
    servers: ['1.1.1.1', '8.8.8.8'],
  },
];

export function DesktopSetupWizard({ desktopStatus, onCompleted }: DesktopSetupWizardProps) {
  const navigate = useNavigate();
  const [step, setStep] = useState<1 | 2>(1);

  const [plainEnabled, setPlainEnabled] = useState(desktopStatus?.plainEnabled ?? true);
  const [plainPort, setPlainPort] = useState(String(desktopStatus?.plainPort ?? 53));
  const [listenAddress, setListenAddress] = useState(desktopStatus?.listenAddress || '127.0.0.1');
  const [selectedPreset, setSelectedPreset] = useState<string>('cloudflare');
  const [selectedAdapters, setSelectedAdapters] = useState<string[]>(() =>
    desktopStatus?.adapters.map((a) => a.name) ?? [],
  );
  const [applyToWindowsAdapters, setApplyToWindowsAdapters] = useState(true);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!desktopStatus) return;
    setPlainEnabled(desktopStatus.plainEnabled);
    setPlainPort(String(desktopStatus.plainPort));
    if (desktopStatus.listenAddress) {
      setListenAddress(desktopStatus.listenAddress);
    }
    if (desktopStatus.adapters.length > 0) {
      setSelectedAdapters((prev) =>
        prev.length > 0 ? prev : desktopStatus.adapters.map((a) => a.name),
      );
    }
  }, [desktopStatus]);

  const toggleAdapter = (name: string) => {
    setSelectedAdapters((prev) =>
      prev.includes(name) ? prev.filter((a) => a !== name) : [...prev, name],
    );
  };

  const handleFinish = async (event: FormEvent) => {
    event.preventDefault();
    setError(null);
    const parsedPort = Number.parseInt(plainPort, 10);
    if (!Number.isFinite(parsedPort) || parsedPort < 1 || parsedPort > 65535) {
      setError('Port must be between 1 and 65535.');
      return;
    }

    const preset = UPSTREAM_PRESETS.find((p) => p.id === selectedPreset) ?? UPSTREAM_PRESETS[0];
    setSubmitting(true);
    try {
      const updated = await api.completeDesktopSetup({
        plainEnabled,
        plainPort: parsedPort,
        listenAddress: listenAddress.trim() || '127.0.0.1',
        upstreams: preset.servers,
        selectedAdapters,
        applyToWindowsAdapters: applyToWindowsAdapters && parsedPort === 53 && selectedAdapters.length > 0,
      });
      await onCompleted(updated);
      navigate('/main', { replace: true });
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to save desktop configuration.');
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <div className="flex min-h-screen items-center justify-center bg-[#181818] px-4 py-8 text-[#cccccc]">
      <div className="w-full max-w-2xl rounded-lg border border-[#2b2b2b] bg-[#1e1e1e] p-6 shadow-2xl">
        <div className="flex items-center justify-between border-b border-[#2b2b2b] pb-4">
          <div className="flex items-center gap-3">
            <div className="flex h-9 w-9 items-center justify-center rounded-md border border-[#383838] bg-[#252526] text-[var(--accent)]">
              <Laptop className="h-4 w-4" />
            </div>
            <div>
              <h1 className="text-base font-semibold text-white">Mendako Desktop Setup</h1>
              <p className="text-xs text-zinc-400">
                Configure your local Windows DNS listener and network adapter routing.
              </p>
            </div>
          </div>

          <div className="flex items-center gap-2 text-xs">
            <span
              className={`rounded px-2 py-0.5 font-medium ${
                step === 1
                  ? 'bg-[var(--accent)] text-[var(--accent-fg)]'
                  : 'bg-[#252526] text-emerald-400'
              }`}
            >
              1. DNS & Upstreams
            </span>
            <span
              className={`rounded px-2 py-0.5 font-medium ${
                step === 2
                  ? 'bg-[var(--accent)] text-[var(--accent-fg)]'
                  : 'bg-[#252526] text-zinc-400'
              }`}
            >
              2. Windows Adapters
            </span>
          </div>
        </div>

        <form onSubmit={handleFinish} className="mt-5 space-y-5">
          {step === 1 ? (
            <div className="space-y-5">
              <div className="rounded border border-[#2b2b2b] bg-[#252526] p-4 space-y-4">
                <div className="flex items-center justify-between">
                  <div className="flex items-center gap-2">
                    <Radio className="h-4 w-4 text-[var(--accent)]" />
                    <span className="text-sm font-medium text-white">Plain DNS Listener (UDP / TCP)</span>
                  </div>
                  <label className="flex cursor-pointer items-center gap-2 text-xs text-zinc-300">
                    <input
                      type="checkbox"
                      checked={plainEnabled}
                      onChange={(e) => setPlainEnabled(e.target.checked)}
                      className="rounded border-[#3c3c3c] bg-[#1e1e1e]"
                    />
                    Enabled
                  </label>
                </div>

                <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                  <div>
                    <label className="block text-xs font-medium text-zinc-400">Bind IP Address</label>
                    <select
                      value={listenAddress}
                      onChange={(e) => setListenAddress(e.target.value)}
                      className="ui-input mt-1 w-full"
                    >
                      <option value="127.0.0.1">127.0.0.1 (This PC only - Recommended)</option>
                      <option value="0.0.0.0">0.0.0.0 (All local IPv4 interfaces)</option>
                      <option value="::">:: (Dual-stack IPv4 + IPv6)</option>
                    </select>
                  </div>

                  <div>
                    <label className="block text-xs font-medium text-zinc-400">DNS Port</label>
                    <input
                      type="number"
                      min={1}
                      max={65535}
                      value={plainPort}
                      onChange={(e) => setPlainPort(e.target.value)}
                      className="ui-input mt-1 w-full font-mono"
                    />
                  </div>
                </div>
                {Number.parseInt(plainPort, 10) !== 53 && (
                  <p className="text-xs text-amber-400">
                    Note: Windows system adapter DNS settings always send queries to port 53. Non-53 ports work for manual DNS client testing.
                  </p>
                )}
              </div>

              <div className="space-y-2.5">
                <div className="flex items-center gap-2 text-xs font-medium text-zinc-300">
                  <Server className="h-3.5 w-3.5 text-zinc-400" />
                  <span>Upstream Resolver Preset</span>
                </div>
                <div className="grid grid-cols-1 gap-2 sm:grid-cols-2">
                  {UPSTREAM_PRESETS.map((preset) => {
                    const active = selectedPreset === preset.id;
                    return (
                      <button
                        key={preset.id}
                        type="button"
                        onClick={() => setSelectedPreset(preset.id)}
                        className={`rounded border p-3 text-left transition ${
                          active
                            ? 'border-[var(--accent)] bg-[#252526] text-white'
                            : 'border-[#2b2b2b] bg-[#1b1b1c] text-zinc-300 hover:border-[#3c3c3c]'
                        }`}
                      >
                        <div className="flex items-center justify-between">
                          <span className="text-xs font-semibold">{preset.label}</span>
                          {active && <CheckCircle2 className="h-3.5 w-3.5 text-[var(--accent)]" />}
                        </div>
                        <p className="mt-1 text-[11px] text-zinc-400">{preset.subtitle}</p>
                      </button>
                    );
                  })}
                </div>
              </div>

              <div className="flex justify-end border-t border-[#2b2b2b] pt-4">
                <button
                  type="button"
                  onClick={() => setStep(2)}
                  className="btn-primary flex items-center gap-1.5"
                >
                  <span>Next: Windows Adapters</span>
                  <ArrowRight className="h-3.5 w-3.5" />
                </button>
              </div>
            </div>
          ) : (
            <div className="space-y-5">
              <div className="rounded border border-[#2b2b2b] bg-[#252526] p-4 space-y-3">
                <div className="flex items-center justify-between">
                  <div className="flex items-center gap-2">
                    <Network className="h-4 w-4 text-[var(--accent)]" />
                    <span className="text-sm font-medium text-white">Select Network Adapters</span>
                  </div>
                  <label className="flex cursor-pointer items-center gap-2 text-xs text-zinc-300">
                    <input
                      type="checkbox"
                      checked={applyToWindowsAdapters}
                      onChange={(e) => setApplyToWindowsAdapters(e.target.checked)}
                    />
                    Switch system DNS automatically
                  </label>
                </div>

                {desktopStatus?.adapters.length ? (
                  <div className="divide-y divide-[#2b2b2b] rounded border border-[#2b2b2b] bg-[#1b1b1c]">
                    {desktopStatus.adapters.map((adapter) => {
                      const checked = selectedAdapters.includes(adapter.name);
                      return (
                        <label
                          key={adapter.name}
                          className="flex cursor-pointer items-center justify-between gap-3 px-3 py-2.5 text-xs hover:bg-[#232325]"
                        >
                          <div className="flex items-center gap-2.5">
                            <input
                              type="checkbox"
                              checked={checked}
                              onChange={() => toggleAdapter(adapter.name)}
                              disabled={!applyToWindowsAdapters}
                            />
                            <div>
                              <div className="font-medium text-white">{adapter.name}</div>
                              <div className="text-[11px] text-zinc-400">{adapter.description}</div>
                            </div>
                          </div>
                          <div className="text-right font-mono text-[11px] text-zinc-400">
                            {adapter.ipv4DnsServers.length > 0
                              ? adapter.ipv4DnsServers.join(', ')
                              : 'DHCP'}
                          </div>
                        </label>
                      );
                    })}
                  </div>
                ) : (
                  <div className="rounded border border-[#2b2b2b] bg-[#1b1b1c] px-3 py-3 text-xs text-zinc-400">
                    No active Ethernet/Wi-Fi adapters detected yet. You can bind adapters later from the Overview page.
                  </div>
                )}

                <div className="flex items-start gap-2 rounded border border-emerald-800/40 bg-emerald-950/20 px-3 py-2 text-[11px] text-emerald-300">
                  <ShieldCheck className="mt-0.5 h-3.5 w-3.5 shrink-0" />
                  <span>
                    Before switching DNS to 127.0.0.1, Mendako backs up your current DHCP/static DNS settings and automatically restores them when you close the app.
                  </span>
                </div>
              </div>

              {error && (
                <div className="rounded border border-rose-800/60 bg-rose-950/40 px-3 py-2 text-xs text-rose-300">
                  {error}
                </div>
              )}

              <div className="flex items-center justify-between border-t border-[#2b2b2b] pt-4">
                <button
                  type="button"
                  onClick={() => setStep(1)}
                  className="btn-secondary"
                >
                  Back
                </button>
                <button
                  type="submit"
                  disabled={submitting}
                  className="btn-primary flex items-center gap-1.5"
                >
                  <Check className="h-3.5 w-3.5" />
                  <span>{submitting ? 'Applying configuration...' : 'Start Local DNS & Open Dashboard'}</span>
                </button>
              </div>
            </div>
          )}
        </form>
      </div>
    </div>
  );
}
