import { useEffect, useState } from 'react';
import { api, type ServerSetting } from '../api/client';
import type { EdgeKind, FrontendSettings } from '../settings/storage';

interface SettingsPageProps {
  visualSettings: FrontendSettings;
  onChangeVisual: (next: FrontendSettings) => void;
  serverSettings: ServerSetting[];
  onServerSettingsChanged: () => Promise<void>;
}

const EDGE_OPTIONS: { value: EdgeKind; label: string }[] = [
  { value: 'smoothstep', label: 'Smoothstep (rounded orthogonal)' },
  { value: 'default', label: 'Bezier (curved)' },
  { value: 'step', label: 'Step (sharp orthogonal)' },
  { value: 'straight', label: 'Straight' },
];

function getSettingMap(list: ServerSetting[]): Map<string, string> {
  const map = new Map<string, string>();
  for (const item of list) {
    map.set(item.key, item.value ?? '');
  }
  return map;
}

function readBool(map: Map<string, string>, key: string, fallback: boolean): boolean {
  const raw = map.get(key);
  if (raw === undefined || raw === '') return fallback;
  return raw.toLowerCase() === 'true';
}

function readStr(map: Map<string, string>, key: string, fallback: string): string {
  const raw = map.get(key);
  return raw !== undefined && raw !== '' ? raw : fallback;
}

export function SettingsPage({
  visualSettings,
  onChangeVisual,
  serverSettings,
  onServerSettingsChanged,
}: SettingsPageProps) {
  // Visual block state
  const [visualDraft, setVisualDraft] = useState<FrontendSettings>(visualSettings);
  const [visualStatus, setVisualStatus] = useState<string | null>(null);

  // DNS listener block state
  const [udpEnabled, setUdpEnabled] = useState(true);
  const [tcpEnabled, setTcpEnabled] = useState(true);
  const [dnsListenAddress, setDnsListenAddress] = useState('0.0.0.0');
  const [dnsPort, setDnsPort] = useState('53');
  const [dnsSaving, setDnsSaving] = useState(false);
  const [dnsStatus, setDnsStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // DoH & logging block state
  const [dohEnabled, setDohEnabled] = useState(true);
  const [dohPath, setDohPath] = useState('/dns-query');
  const [queryLogging, setQueryLogging] = useState(true);
  const [dohSaving, setDohSaving] = useState(false);
  const [dohStatus, setDohStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // Admin TLS certificate block state
  const [tlsPfxBase64, setTlsPfxBase64] = useState('');
  const [tlsUpdatedAt, setTlsUpdatedAt] = useState<string | null>(null);
  const [tlsSaving, setTlsSaving] = useState(false);
  const [tlsStatus, setTlsStatus] = useState<{ ok: boolean; text: string } | null>(null);

  useEffect(() => {
    setVisualDraft(visualSettings);
  }, [visualSettings]);

  useEffect(() => {
    const map = getSettingMap(serverSettings);

    setUdpEnabled(readBool(map, 'dns_udp_enabled', true));
    setTcpEnabled(readBool(map, 'dns_tcp_enabled', true));
    setDnsListenAddress(readStr(map, 'dns_listen_address', '0.0.0.0'));
    setDnsPort(readStr(map, 'dns_port', '53'));

    setDohEnabled(readBool(map, 'doh_enabled', true));
    setDohPath(readStr(map, 'doh_path', '/dns-query'));
    setQueryLogging(readBool(map, 'dns_query_logging', true));

    const tlsEntry = serverSettings.find((s) => s.key === 'admin_tls_pfx');
    setTlsPfxBase64(tlsEntry?.value ?? '');
    setTlsUpdatedAt(tlsEntry?.updatedAtUtc ?? null);
  }, [serverSettings]);

  const handleSaveVisual = () => {
    onChangeVisual(visualDraft);
    setVisualStatus('Saved.');
  };

  const handleSaveDnsBlock = async () => {
    setDnsSaving(true);
    setDnsStatus(null);
    try {
      await Promise.all([
        api.setServerSetting('dns_udp_enabled', String(udpEnabled)),
        api.setServerSetting('dns_tcp_enabled', String(tcpEnabled)),
        api.setServerSetting('dns_listen_address', dnsListenAddress.trim() || '0.0.0.0'),
        api.setServerSetting('dns_port', dnsPort.trim() || '53'),
      ]);
      setDnsStatus({ ok: true, text: 'DNS server configuration saved.' });
      await onServerSettingsChanged();
    } catch (err) {
      setDnsStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save DNS configuration.',
      });
    } finally {
      setDnsSaving(false);
    }
  };

  const handleSaveDohBlock = async () => {
    setDohSaving(true);
    setDohStatus(null);
    try {
      await Promise.all([
        api.setServerSetting('doh_enabled', String(dohEnabled)),
        api.setServerSetting('doh_path', dohPath.trim() || '/dns-query'),
        api.setServerSetting('dns_query_logging', String(queryLogging)),
      ]);
      setDohStatus({ ok: true, text: 'DoH & logging configuration saved.' });
      await onServerSettingsChanged();
    } catch (err) {
      setDohStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save DoH configuration.',
      });
    } finally {
      setDohSaving(false);
    }
  };

  const handlePfxFileUpload = async (file: File | undefined) => {
    if (!file) return;
    const buffer = await file.arrayBuffer();
    const bytes = new Uint8Array(buffer);
    let binary = '';
    for (let i = 0; i < bytes.length; i++) {
      binary += String.fromCharCode(bytes[i]);
    }
    setTlsPfxBase64(btoa(binary));
    setTlsStatus({ ok: true, text: `Loaded '${file.name}' (${bytes.length} bytes). Click Save to apply.` });
  };

  const handleSaveTlsBlock = async () => {
    setTlsSaving(true);
    setTlsStatus(null);
    try {
      const saved = await api.setServerSetting('admin_tls_pfx', tlsPfxBase64.trim());
      setTlsUpdatedAt(saved.updatedAtUtc ?? null);
      setTlsStatus({ ok: true, text: 'Admin TLS certificate saved.' });
      await onServerSettingsChanged();
    } catch (err) {
      setTlsStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save TLS certificate.',
      });
    } finally {
      setTlsSaving(false);
    }
  };

  return (
    <main className="min-h-0 flex-1 overflow-y-auto bg-[#1e1e1e] p-6">
      <div className="mx-auto max-w-3xl space-y-6">
        {/* 1. Visual settings block */}
        <section className="rounded border border-[#2b2b2b] bg-[#181818] p-6">
          <h2 className="text-base font-medium text-white">Pipeline visual settings</h2>
          <p className="mt-1 text-xs text-zinc-400">
            Configure how links and animations render in the DNS pipeline editor.
          </p>

          <div className="mt-6 space-y-5">
            <label className="flex cursor-pointer items-start gap-3">
              <input
                type="checkbox"
                checked={visualDraft.animatedEdges}
                onChange={(e) =>
                  setVisualDraft((prev) => ({ ...prev, animatedEdges: e.target.checked }))
                }
                className="mt-0.5 h-4 w-4 accent-[#68b67b]"
              />
              <div>
                <div className="text-xs font-medium text-zinc-200">Animated edges</div>
                <div className="mt-0.5 text-xs text-zinc-400">
                  Show animated flow direction along pipeline connections.
                </div>
              </div>
            </label>

            <div>
              <label className="block text-xs font-medium text-zinc-200">Edge style</label>
              <p className="mt-0.5 text-xs text-zinc-400">
                Line geometry used to draw links between pipeline nodes.
              </p>
              <select
                value={visualDraft.edgeType}
                onChange={(e) =>
                  setVisualDraft((prev) => ({
                    ...prev,
                    edgeType: e.target.value as EdgeKind,
                  }))
                }
                className="mt-2 w-full max-w-md rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-2 text-xs text-white focus:border-white focus:outline-none"
              >
                {EDGE_OPTIONS.map((opt) => (
                  <option key={opt.value} value={opt.value}>
                    {opt.label}
                  </option>
                ))}
              </select>
            </div>

            <div className="flex items-center gap-3 pt-1">
              <button
                type="button"
                onClick={handleSaveVisual}
                className="rounded bg-[#68b67b] px-4 py-1.5 text-xs font-medium text-[#0f1711] transition hover:bg-[#7ac48c]"
              >
                Save
              </button>
              {visualStatus && (
                <span className="text-xs text-zinc-400">{visualStatus}</span>
              )}
            </div>
          </div>
        </section>

        {/* 2. Server DNS listener block */}
        <section className="rounded border border-[#2b2b2b] bg-[#181818] p-6">
          <h2 className="text-base font-medium text-white">DNS server configuration</h2>
          <p className="mt-1 text-xs text-zinc-400">
            Configure plain DNS listeners and network binding settings.
          </p>

          <div className="mt-6 space-y-5">
            <label className="flex cursor-pointer items-start gap-3">
              <input
                type="checkbox"
                checked={udpEnabled}
                onChange={(e) => setUdpEnabled(e.target.checked)}
                className="mt-0.5 h-4 w-4 accent-[#68b67b]"
              />
              <div>
                <div className="text-xs font-medium text-zinc-200">Enable UDP listener</div>
                <div className="mt-0.5 text-xs text-zinc-400">
                  Accept standard DNS queries over UDP.
                </div>
              </div>
            </label>

            <label className="flex cursor-pointer items-start gap-3">
              <input
                type="checkbox"
                checked={tcpEnabled}
                onChange={(e) => setTcpEnabled(e.target.checked)}
                className="mt-0.5 h-4 w-4 accent-[#68b67b]"
              />
              <div>
                <div className="text-xs font-medium text-zinc-200">Enable TCP listener</div>
                <div className="mt-0.5 text-xs text-zinc-400">
                  Accept DNS queries over TCP (required for large responses and DNSSEC).
                </div>
              </div>
            </label>

            <div>
              <label className="block text-xs font-medium text-zinc-200">Listen address</label>
              <p className="mt-0.5 text-xs text-zinc-400">
                IP address to bind the DNS listener on.
              </p>
              <input
                type="text"
                value={dnsListenAddress}
                onChange={(e) => setDnsListenAddress(e.target.value)}
                className="mt-2 w-full max-w-md rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-2 font-mono text-xs text-white focus:border-white focus:outline-none"
              />
            </div>

            <div>
              <label className="block text-xs font-medium text-zinc-200">DNS port</label>
              <p className="mt-0.5 text-xs text-zinc-400">
                Port number for UDP/TCP DNS traffic (default is 53).
              </p>
              <input
                type="number"
                value={dnsPort}
                onChange={(e) => setDnsPort(e.target.value)}
                className="mt-2 w-full max-w-md rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-2 font-mono text-xs text-white focus:border-white focus:outline-none"
              />
            </div>

            <div className="flex items-center gap-3 pt-1">
              <button
                type="button"
                onClick={() => void handleSaveDnsBlock()}
                disabled={dnsSaving}
                className="rounded bg-[#68b67b] px-4 py-1.5 text-xs font-medium text-[#0f1711] transition hover:bg-[#7ac48c] disabled:opacity-50"
              >
                {dnsSaving ? 'Saving...' : 'Save configuration'}
              </button>
              {dnsStatus && (
                <span className={`text-xs ${dnsStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                  {dnsStatus.text}
                </span>
              )}
            </div>
          </div>
        </section>

        {/* 3. Server DoH & logging block */}
        <section className="rounded border border-[#2b2b2b] bg-[#181818] p-6">
          <h2 className="text-base font-medium text-white">DNS-over-HTTPS &amp; logging</h2>
          <p className="mt-1 text-xs text-zinc-400">
            Configure the DoH HTTP endpoint and request logging behavior.
          </p>

          <div className="mt-6 space-y-5">
            <label className="flex cursor-pointer items-start gap-3">
              <input
                type="checkbox"
                checked={dohEnabled}
                onChange={(e) => setDohEnabled(e.target.checked)}
                className="mt-0.5 h-4 w-4 accent-[#68b67b]"
              />
              <div>
                <div className="text-xs font-medium text-zinc-200">Enable DNS-over-HTTPS</div>
                <div className="mt-0.5 text-xs text-zinc-400">
                  Serve encrypted DNS queries over HTTPS on the web server port.
                </div>
              </div>
            </label>

            <div>
              <label className="block text-xs font-medium text-zinc-200">DoH route path</label>
              <p className="mt-0.5 text-xs text-zinc-400">
                URL path exposed for DNS-over-HTTPS requests.
              </p>
              <input
                type="text"
                value={dohPath}
                onChange={(e) => setDohPath(e.target.value)}
                className="mt-2 w-full max-w-md rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-2 font-mono text-xs text-white focus:border-white focus:outline-none"
              />
            </div>

            <label className="flex cursor-pointer items-start gap-3">
              <input
                type="checkbox"
                checked={queryLogging}
                onChange={(e) => setQueryLogging(e.target.checked)}
                className="mt-0.5 h-4 w-4 accent-[#68b67b]"
              />
              <div>
                <div className="text-xs font-medium text-zinc-200">Log DNS queries</div>
                <div className="mt-0.5 text-xs text-zinc-400">
                  Write incoming DNS query details to application logs.
                </div>
              </div>
            </label>

            <div className="flex items-center gap-3 pt-1">
              <button
                type="button"
                onClick={() => void handleSaveDohBlock()}
                disabled={dohSaving}
                className="rounded bg-[#68b67b] px-4 py-1.5 text-xs font-medium text-[#0f1711] transition hover:bg-[#7ac48c] disabled:opacity-50"
              >
                {dohSaving ? 'Saving...' : 'Save configuration'}
              </button>
              {dohStatus && (
                <span className={`text-xs ${dohStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                  {dohStatus.text}
                </span>
              )}
            </div>
          </div>
        </section>

        {/* 4. Server Admin TLS certificate block */}
        <section className="rounded border border-[#2b2b2b] bg-[#181818] p-6">
          <h2 className="text-base font-medium text-white">Admin TLS certificate</h2>
          <p className="mt-1 text-xs text-zinc-400">
            Manage the PKCS#12 (PFX) certificate used by the HTTPS web server on port 8081.
          </p>

          <div className="mt-6 space-y-5">
            <div>
              <div className="flex items-baseline justify-between">
                <label className="block text-xs font-medium text-zinc-200">
                  PFX container (Base64)
                </label>
                {tlsUpdatedAt && (
                  <span className="font-mono text-[11px] text-zinc-500">
                    Updated: {new Date(tlsUpdatedAt).toLocaleString()}
                  </span>
                )}
              </div>
              <p className="mt-0.5 text-xs text-zinc-400">
                Paste a base64-encoded PFX container or upload a <code className="text-zinc-300">.pfx</code> file.
              </p>
              <textarea
                rows={4}
                value={tlsPfxBase64}
                onChange={(e) => setTlsPfxBase64(e.target.value)}
                placeholder="Base64 PFX certificate..."
                className="mt-2 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] p-3 font-mono text-xs text-white placeholder-zinc-500 focus:border-white focus:outline-none"
              />
            </div>

            <div className="flex flex-wrap items-center gap-3 pt-1">
              <button
                type="button"
                onClick={() => void handleSaveTlsBlock()}
                disabled={tlsSaving || !tlsPfxBase64.trim()}
                className="rounded bg-[#68b67b] px-4 py-1.5 text-xs font-medium text-[#0f1711] transition hover:bg-[#7ac48c] disabled:opacity-50"
              >
                {tlsSaving ? 'Saving...' : 'Save configuration'}
              </button>

              <label className="cursor-pointer rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-1.5 text-xs text-zinc-200 transition hover:border-white hover:text-white">
                Upload .pfx
                <input
                  type="file"
                  accept=".pfx,.p12"
                  onChange={(e) => void handlePfxFileUpload(e.target.files?.[0])}
                  className="hidden"
                />
              </label>

              {tlsStatus && (
                <span className={`text-xs ${tlsStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                  {tlsStatus.text}
                </span>
              )}
            </div>
          </div>
        </section>
      </div>
    </main>
  );
}
