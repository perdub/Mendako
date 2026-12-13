import { useEffect, useMemo, useRef, useState } from 'react';
import { Search } from 'lucide-react';
import { api, type ServerSetting } from '../api/client';
import {
  ACCENT_THEMES,
  type AccentThemeId,
  type EdgeKind,
  type FrontendSettings,
} from '../settings/storage';

interface SettingsPageProps {
  visualSettings: FrontendSettings;
  onChangeVisual: (next: FrontendSettings) => void;
  serverSettings: ServerSetting[];
  onServerSettingsChanged: () => Promise<void>;
}

interface SectionMeta {
  id: string;
  title: string;
  group: 'Visual' | 'Server';
  keywords: string;
}

const SECTIONS: SectionMeta[] = [
  {
    id: 'appearance',
    title: 'Color Theme',
    group: 'Visual',
    keywords: 'color theme accent scheme palette green blue amber violet rose monochrome',
  },
  {
    id: 'pipeline-visual',
    title: 'Pipeline Graph',
    group: 'Visual',
    keywords: 'pipeline visual animated dashed solid lines edges style color smoothstep bezier step straight',
  },
  {
    id: 'dns-server',
    title: 'DNS Server',
    group: 'Server',
    keywords: 'dns udp tcp listener listen address port 53',
  },
  {
    id: 'doh-logging',
    title: 'DoH & Logging',
    group: 'Server',
    keywords: 'doh dns over https route path query logging',
  },
  {
    id: 'tls-certificate',
    title: 'Admin TLS Certificate',
    group: 'Server',
    keywords: 'tls ssl certificate pfx pkcs12 base64 upload https 8081',
  },
];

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
  const scrollContainerRef = useRef<HTMLDivElement>(null);
  const sectionRefs = useRef<Record<string, HTMLElement | null>>({});

  const [search, setSearch] = useState('');
  const [activeSection, setActiveSection] = useState<string>('appearance');

  // Visual state
  const [themeDraft, setThemeDraft] = useState<AccentThemeId>(visualSettings.accentTheme);
  const [themeStatus, setThemeStatus] = useState<string | null>(null);

  const [visualDraft, setVisualDraft] = useState<FrontendSettings>(visualSettings);
  const [visualStatus, setVisualStatus] = useState<string | null>(null);

  // Server DNS state
  const [udpEnabled, setUdpEnabled] = useState(true);
  const [tcpEnabled, setTcpEnabled] = useState(true);
  const [dnsListenAddress, setDnsListenAddress] = useState('0.0.0.0');
  const [dnsPort, setDnsPort] = useState('53');
  const [dnsSaving, setDnsSaving] = useState(false);
  const [dnsStatus, setDnsStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // Server DoH & logging state
  const [dohEnabled, setDohEnabled] = useState(true);
  const [dohPath, setDohPath] = useState('/dns-query');
  const [queryLogging, setQueryLogging] = useState(true);
  const [dohSaving, setDohSaving] = useState(false);
  const [dohStatus, setDohStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // Server TLS cert state
  const [tlsPfxBase64, setTlsPfxBase64] = useState('');
  const [tlsUpdatedAt, setTlsUpdatedAt] = useState<string | null>(null);
  const [tlsSaving, setTlsSaving] = useState(false);
  const [tlsStatus, setTlsStatus] = useState<{ ok: boolean; text: string } | null>(null);

  useEffect(() => {
    setVisualDraft(visualSettings);
    setThemeDraft(visualSettings.accentTheme);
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

  const matchingSectionIds = useMemo(() => {
    const q = search.trim().toLowerCase();
    if (!q) return new Set(SECTIONS.map((s) => s.id));
    return new Set(
      SECTIONS.filter(
        (s) =>
          s.title.toLowerCase().includes(q) ||
          s.group.toLowerCase().includes(q) ||
          s.keywords.toLowerCase().includes(q),
      ).map((s) => s.id),
    );
  }, [search]);

  const handleScroll = () => {
    const container = scrollContainerRef.current;
    if (!container) return;
    const containerTop = container.getBoundingClientRect().top;

    let closestId = activeSection;
    let closestDistance = Number.POSITIVE_INFINITY;

    for (const section of SECTIONS) {
      if (!matchingSectionIds.has(section.id)) continue;
      const el = sectionRefs.current[section.id];
      if (!el) continue;
      const dist = Math.abs(el.getBoundingClientRect().top - containerTop - 24);
      if (dist < closestDistance) {
        closestDistance = dist;
        closestId = section.id;
      }
    }

    if (closestId !== activeSection) {
      setActiveSection(closestId);
    }
  };

  const scrollToSection = (id: string) => {
    setActiveSection(id);
    const el = sectionRefs.current[id];
    if (el) {
      el.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
  };

  const handleSelectTheme = (themeId: AccentThemeId) => {
    setThemeDraft(themeId);
    onChangeVisual({ ...visualSettings, accentTheme: themeId });
    setThemeStatus(`Applied '${ACCENT_THEMES[themeId].label}'.`);
  };

  const handleSaveVisual = () => {
    onChangeVisual({ ...visualDraft, accentTheme: themeDraft });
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
    setTlsStatus({
      ok: true,
      text: `Loaded '${file.name}' (${bytes.length} bytes). Click Save configuration to apply.`,
    });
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

  const showSection = (id: string) => matchingSectionIds.has(id);

  return (
    <div className="flex min-h-0 flex-1 bg-[#1e1e1e]">
      <main
        ref={scrollContainerRef}
        onScroll={handleScroll}
        className="min-w-0 flex-1 overflow-y-auto px-6 py-6"
      >
        <div className="mx-auto max-w-2xl space-y-8">
          {/* 1. Color Theme */}
          {showSection('appearance') && (
            <section
              ref={(el) => {
                sectionRefs.current.appearance = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">Color theme</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Choose the accent color used for active items, buttons, and highlights across the interface.
              </p>

              <div className="mt-5 flex flex-wrap gap-2">
                {(Object.keys(ACCENT_THEMES) as AccentThemeId[]).map((id) => {
                  const meta = ACCENT_THEMES[id];
                  const active = themeDraft === id;
                  return (
                    <button
                      key={id}
                      type="button"
                      onClick={() => handleSelectTheme(id)}
                      className={`inline-flex items-center gap-2 rounded border px-3 py-1.5 text-xs transition ${
                        active
                          ? 'border-[var(--accent)] text-white'
                          : 'border-[#333333] text-zinc-400 hover:border-zinc-500 hover:text-zinc-200'
                      }`}
                    >
                      <span
                        className="h-3 w-3 rounded-full"
                        style={{ backgroundColor: meta.color }}
                      />
                      <span>{meta.label}</span>
                    </button>
                  );
                })}
              </div>

              {themeStatus && (
                <div className="mt-3 text-xs text-zinc-400">{themeStatus}</div>
              )}
            </section>
          )}

          {/* 2. Pipeline visual settings */}
          {showSection('pipeline-visual') && (
            <section
              ref={(el) => {
                sectionRefs.current['pipeline-visual'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">Pipeline visual settings</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Configure how links and animations render in the DNS pipeline editor.
              </p>

              <div className="mt-5 space-y-5">
                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={visualDraft.animatedEdges}
                    onChange={(e) =>
                      setVisualDraft((prev) => ({
                        ...prev,
                        animatedEdges: e.target.checked,
                      }))
                    }
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                  />
                  <div>
                    <div className="text-xs font-medium text-zinc-200">
                      Animated dashed edges
                    </div>
                    <div className="mt-0.5 text-xs text-zinc-400">
                      Show moving dashed flow lines. Disable for solid lines without dashes.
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
                    className="mt-2 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  >
                    {EDGE_OPTIONS.map((opt) => (
                      <option key={opt.value} value={opt.value}>
                        {opt.label}
                      </option>
                    ))}
                  </select>
                </div>

                <div>
                  <label className="block text-xs font-medium text-zinc-200">Edge color</label>
                  <p className="mt-0.5 text-xs text-zinc-400">
                    Color of connection lines and direction arrows in the graph.
                  </p>
                  <div className="mt-2 flex flex-wrap items-center gap-2">
                    <input
                      type="color"
                      value={visualDraft.edgeColor}
                      onChange={(e) =>
                        setVisualDraft((prev) => ({ ...prev, edgeColor: e.target.value }))
                      }
                      className="h-8 w-10 cursor-pointer rounded border border-[#363636] bg-[#1e1e1e] p-0.5"
                    />
                    <input
                      type="text"
                      value={visualDraft.edgeColor}
                      onChange={(e) =>
                        setVisualDraft((prev) => ({ ...prev, edgeColor: e.target.value }))
                      }
                      className="w-28 rounded border border-[#363636] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                    {['#a1a1aa', '#ffffff', '#68b67b', '#3b82f6', '#f59e0b', '#f43f5e'].map(
                      (preset) => (
                        <button
                          key={preset}
                          type="button"
                          onClick={() =>
                            setVisualDraft((prev) => ({ ...prev, edgeColor: preset }))
                          }
                          title={preset}
                          className={`h-6 w-6 rounded border transition ${
                            visualDraft.edgeColor.toLowerCase() === preset
                              ? 'border-white ring-1 ring-white'
                              : 'border-[#363636]'
                          }`}
                          style={{ backgroundColor: preset }}
                        />
                      ),
                    )}
                  </div>
                </div>

                <div className="flex items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={handleSaveVisual}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)]"
                  >
                    Save
                  </button>
                  {visualStatus && (
                    <span className="text-xs text-zinc-400">{visualStatus}</span>
                  )}
                </div>
              </div>
            </section>
          )}

          {/* 3. DNS server configuration */}
          {showSection('dns-server') && (
            <section
              ref={(el) => {
                sectionRefs.current['dns-server'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">DNS server configuration</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Configure plain DNS listeners and network binding settings.
              </p>

              <div className="mt-5 space-y-5">
                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={udpEnabled}
                    onChange={(e) => setUdpEnabled(e.target.checked)}
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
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
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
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
                    className="mt-2 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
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
                    className="mt-2 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <div className="flex items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={() => void handleSaveDnsBlock()}
                    disabled={dnsSaving}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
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
          )}

          {/* 4. DoH & Logging */}
          {showSection('doh-logging') && (
            <section
              ref={(el) => {
                sectionRefs.current['doh-logging'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">DNS-over-HTTPS &amp; logging</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Configure the DoH HTTP endpoint and request logging behavior.
              </p>

              <div className="mt-5 space-y-5">
                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={dohEnabled}
                    onChange={(e) => setDohEnabled(e.target.checked)}
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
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
                    className="mt-2 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={queryLogging}
                    onChange={(e) => setQueryLogging(e.target.checked)}
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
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
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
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
          )}

          {/* 5. Admin TLS certificate */}
          {showSection('tls-certificate') && (
            <section
              ref={(el) => {
                sectionRefs.current['tls-certificate'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">Admin TLS certificate</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Manage the PKCS#12 (PFX) certificate used by the HTTPS web server on port 8081.
              </p>

              <div className="mt-5 space-y-5">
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
                    Paste a base64-encoded PFX container or upload a{' '}
                    <code className="text-zinc-300">.pfx</code> file.
                  </p>
                  <textarea
                    rows={4}
                    value={tlsPfxBase64}
                    onChange={(e) => setTlsPfxBase64(e.target.value)}
                    placeholder="Base64 PFX certificate..."
                    className="mt-2 w-full rounded border border-[#363636] bg-[#1e1e1e] p-3 font-mono text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <div className="flex flex-wrap items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={() => void handleSaveTlsBlock()}
                    disabled={tlsSaving || !tlsPfxBase64.trim()}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    {tlsSaving ? 'Saving...' : 'Save configuration'}
                  </button>

                  <label className="cursor-pointer rounded border border-[#363636] px-3 py-1.5 text-xs text-zinc-200 transition hover:border-[var(--accent)] hover:text-white">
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
          )}

          {matchingSectionIds.size === 0 && (
            <div className="py-12 text-center text-xs text-zinc-500">
              No settings match &ldquo;{search}&rdquo;.
            </div>
          )}
        </div>
      </main>

      {/* Right search + topic scroll navigation */}
      <aside className="hidden w-64 shrink-0 flex-col border-l border-[#2a2a2a] p-4 lg:flex">
        <div className="flex items-center gap-2 rounded border border-[#363636] px-2.5 py-1.5 focus-within:border-[var(--accent)]">
          <Search className="h-3.5 w-3.5 shrink-0 text-zinc-400" />
          <input
            type="text"
            value={search}
            onChange={(e) => setSearch(e.target.value)}
            placeholder="Search settings..."
            className="w-full bg-transparent text-xs text-white placeholder-zinc-500 focus:outline-none"
          />
        </div>

        <div className="mt-5 space-y-4 overflow-y-auto">
          {(['Visual', 'Server'] as const).map((group) => {
            const items = SECTIONS.filter(
              (s) => s.group === group && matchingSectionIds.has(s.id),
            );
            if (items.length === 0) return null;

            return (
              <div key={group}>
                <div className="px-2 text-[11px] font-medium text-zinc-500">{group}</div>
                <div className="mt-1 space-y-0.5">
                  {items.map((item) => {
                    const active = activeSection === item.id;
                    return (
                      <button
                        key={item.id}
                        type="button"
                        onClick={() => scrollToSection(item.id)}
                        className={`block w-full border-l-2 px-2.5 py-1.5 text-left text-xs transition ${
                          active
                            ? 'border-[var(--accent)] text-white'
                            : 'border-transparent text-zinc-400 hover:border-zinc-600 hover:text-zinc-200'
                        }`}
                      >
                        {item.title}
                      </button>
                    );
                  })}
                </div>
              </div>
            );
          })}
        </div>
      </aside>
    </div>
  );
}
