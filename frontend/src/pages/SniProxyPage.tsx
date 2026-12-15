import { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Activity,
  AlertTriangle,
  ChevronDown,
  ChevronRight,
  Pencil,
  Plus,
  RefreshCw,
  Save,
  Shield,
  Trash2,
  X,
} from 'lucide-react';
import {
  api,
  type DomainListDto,
  type IngressSettingsDto,
  type IngressStatusDto,
  type ServiceStatus,
  type SniRouteDto,
} from '../api/client';

interface SniProxyPageProps {
  serviceStatus: ServiceStatus | null;
}

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

export function SniProxyPage({ serviceStatus }: SniProxyPageProps) {
  const [status, setStatus] = useState<IngressStatusDto | null>(null);
  const [settings, setSettings] = useState<IngressSettingsDto | null>(null);
  const [routes, setRoutes] = useState<SniRouteDto[]>([]);
  const [domainLists, setDomainLists] = useState<DomainListDto[]>([]);
  const [loading, setLoading] = useState(false);
  const [feedback, setFeedback] = useState<{ ok: boolean; text: string } | null>(null);

  // Route form
  const [editingId, setEditingId] = useState<string | null>(null);
  const [name, setName] = useState('');
  const [enabled, setEnabled] = useState(true);
  const [priority, setPriority] = useState(100);
  const [matchType, setMatchType] = useState<'pattern' | 'list'>('pattern');
  const [pattern, setPattern] = useState('');
  const [domainListId, setDomainListId] = useState('');
  const [protocols, setProtocols] = useState<string[]>(['http', 'tls', 'quic']);
  const [mode, setMode] = useState('direct');
  const [target, setTarget] = useState('');
  const [proxyProtocol, setProxyProtocol] = useState('none');
  const [outboundBind, setOutboundBind] = useState('');
  const [connectTimeoutSecs, setConnectTimeoutSecs] = useState(5);
  const [idleTimeoutSecs, setIdleTimeoutSecs] = useState(3600);
  const [requireAuth, setRequireAuth] = useState(false);
  const [advancedAuthOpen, setAdvancedAuthOpen] = useState(false);

  const applyRoutePreset = (preset: 'nginx' | 'tor' | 'kestrel' | 'dynamic') => {
    setEditingId(null);
    setEnabled(true);
    setMatchType('pattern');
    setDomainListId('');
    setConnectTimeoutSecs(5);
    setIdleTimeoutSecs(3600);
    setOutboundBind('');
    if (preset === 'nginx') {
      setName('NGINX Backend');
      setPattern('.example.com');
      setProtocols(['http', 'tls', 'quic']);
      setMode('direct');
      setTarget('[2a12:bec4:1bb0:dfc::2]:443');
      setProxyProtocol('v2');
      setRequireAuth(false);
      setPriority(10);
    } else if (preset === 'tor') {
      setName('Tor (.onion)');
      setPattern('\\.onion$');
      setProtocols(['http', 'tls']);
      setMode('socks5');
      setTarget('127.0.0.1:9050');
      setProxyProtocol('none');
      setRequireAuth(false);
      setPriority(20);
    } else if (preset === 'kestrel') {
      setName('Mendako Admin / DoH');
      setPattern('admin.example.com');
      setProtocols(['http', 'tls']);
      setMode('kestrel');
      setTarget('');
      setProxyProtocol('none');
      setRequireAuth(false);
      setPriority(5);
    } else {
      setName('Dynamic SNI (Auth)');
      setPattern('.openai.com');
      setProtocols(['tls', 'quic']);
      setMode('direct');
      setTarget('');
      setProxyProtocol('none');
      setRequireAuth(true);
      setPriority(50);
    }
  };

  const generateHmacSecret = () => {
    if (!settings) return;
    const bytes = new Uint8Array(24);
    crypto.getRandomValues(bytes);
    const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
    setSettings({ ...settings, ipv6HmacSecret: hex });
  };

  const interfaceIps = useMemo(() => {
    const out: { ip: string; label: string }[] = [];
    for (const iface of serviceStatus?.interfaces ?? []) {
      for (const addr of iface.addresses) {
        if (addr.scope === 'link-local' || addr.scope === 'loopback') continue;
        out.push({ ip: addr.address, label: `${addr.address} (${iface.name}, ${addr.scope})` });
      }
    }
    return out;
  }, [serviceStatus]);

  const loadAll = useCallback(async () => {
    setLoading(true);
    try {
      const [st, cfg, list, lists] = await Promise.all([
        api.getIngressStatus(),
        api.getIngressSettings(),
        api.getSniRoutes(),
        api.getDomainLists(),
      ]);
      setStatus(st);
      setSettings(cfg);
      setRoutes(list);
      setDomainLists(lists);
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to load SNI proxy data.',
      });
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void loadAll();
  }, [loadAll]);

  const resetForm = () => {
    setEditingId(null);
    setName('');
    setEnabled(true);
    setPriority(100);
    setMatchType('pattern');
    setPattern('');
    setDomainListId('');
    setProtocols(['http', 'tls', 'quic']);
    setMode('direct');
    setTarget('');
    setProxyProtocol('none');
    setOutboundBind('');
    setConnectTimeoutSecs(5);
    setIdleTimeoutSecs(3600);
    setRequireAuth(false);
  };

  const handleEditRoute = (r: SniRouteDto) => {
    setEditingId(r.id);
    setName(r.name);
    setEnabled(r.enabled);
    setPriority(r.priority);
    if (r.domainListId) {
      setMatchType('list');
      setDomainListId(r.domainListId);
      setPattern(r.pattern);
    } else {
      setMatchType('pattern');
      setDomainListId('');
      setPattern(r.pattern);
    }
    setProtocols(r.protocols.length > 0 ? r.protocols : ['http', 'tls', 'quic']);
    setMode(r.mode);
    setTarget(r.target ?? '');
    setProxyProtocol(r.proxyProtocol);
    setOutboundBind(r.outboundBind ?? '');
    setConnectTimeoutSecs(r.connectTimeoutSecs);
    setIdleTimeoutSecs(r.idleTimeoutSecs);
    setRequireAuth(r.requireAuth ?? false);
  };

  const toggleProtocol = (proto: string) => {
    setProtocols((prev) =>
      prev.includes(proto) ? prev.filter((p) => p !== proto) : [...prev, proto],
    );
  };

  const handleSubmitRoute = async (e: React.FormEvent) => {
    e.preventDefault();
    const useList = matchType === 'list';
    if (useList ? !domainListId.trim() : !pattern.trim()) return;
    const selectedListName = useList
      ? domainLists.find((l) => l.id === domainListId)?.name ?? 'Domain List'
      : '';
    setFeedback(null);
    try {
      const payload = {
        name: name.trim() || (useList ? selectedListName : pattern.trim()),
        enabled,
        priority,
        pattern: useList ? '' : pattern.trim(),
        domainListId: useList ? domainListId : null,
        protocols: protocols.length > 0 ? protocols : ['http', 'tls', 'quic'],
        target: target.trim() || null,
        mode,
        proxyProtocol,
        outboundBind: outboundBind.trim() || null,
        connectTimeoutSecs,
        idleTimeoutSecs,
        requireAuth,
      };
      if (editingId) {
        await api.updateSniRoute(editingId, payload);
        setFeedback({ ok: true, text: 'SNI rule updated and applied.' });
      } else {
        await api.createSniRoute(payload);
        setFeedback({ ok: true, text: 'SNI rule added and applied.' });
      }
      resetForm();
      await loadAll();
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save SNI route.',
      });
    }
  };

  const handleDeleteRoute = async (r: SniRouteDto) => {
    if (!window.confirm(`Delete SNI route '${r.name || r.pattern}'?`)) return;
    try {
      await api.deleteSniRoute(r.id);
      if (editingId === r.id) resetForm();
      await loadAll();
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete SNI route.',
      });
    }
  };

  const handleSaveSettings = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!settings) return;
    setFeedback(null);
    try {
      const updated = await api.updateIngressSettings(settings);
      setSettings(updated);
      const st = await api.getIngressStatus();
      setStatus(st);
      setFeedback({ ok: true, text: 'Ingress settings saved and reloaded.' });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save ingress settings.',
      });
    }
  };

  return (
    <div className="flex-1 space-y-5 overflow-y-auto bg-[#1e1e1e] p-6">
      {/* Status Banner */}
      <section className="rounded border border-[#2b2b2b] bg-[#181818] p-4">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <div className="flex items-center gap-3">
            <Shield className="h-4 w-4 text-[var(--accent)]" />
            <div>
              <div className="text-xs font-semibold text-white">SNI Proxy &amp; Routing</div>
              <div className="mt-0.5 text-[11px] text-zinc-400">
                SNI / HTTP Host routing rules and fallback behavior on ports 80 / 443.
              </div>
            </div>
          </div>

          <div className="flex items-center gap-2">
            <button
              type="button"
              onClick={() => void api.reloadIngress().then(setStatus)}
              className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1 text-xs text-zinc-200 hover:border-white"
            >
              Force Reload
            </button>
            <button
              type="button"
              onClick={() => void loadAll()}
              className="inline-flex items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1 text-xs text-zinc-200 hover:border-white"
            >
              <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} />
              Refresh
            </button>
          </div>
        </div>

        {status && (
          <div className="mt-3 grid grid-cols-2 gap-2 border-t border-[#2b2b2b] pt-3 font-mono text-[11px] sm:grid-cols-6">
            <div className="rounded bg-[#141414] px-2.5 py-1.5">
              <div className="text-zinc-500">TCP Active</div>
              <div className="text-white">{status.stats.activeTcpConns}</div>
            </div>
            <div className="rounded bg-[#141414] px-2.5 py-1.5">
              <div className="text-zinc-500">TCP Total</div>
              <div className="text-white">{status.stats.totalTcpConns}</div>
            </div>
            <div className="rounded bg-[#141414] px-2.5 py-1.5">
              <div className="text-zinc-500">QUIC Active</div>
              <div className="text-white">{status.stats.activeUdpSessions}</div>
            </div>
            <div className="rounded bg-[#141414] px-2.5 py-1.5">
              <div className="text-zinc-500">Tunnels</div>
              <div className="text-white">{status.stats.activeTunnels}</div>
            </div>
            <div className="rounded bg-[#141414] px-2.5 py-1.5">
              <div className="text-zinc-500">Drops</div>
              <div className="text-white">
                {status.stats.routeDrops}
                {(status.stats.droppedEvents ?? 0) > 0 && (
                  <span className="ml-1 text-amber-300" title="Dropped telemetry events">
                    ({status.stats.droppedEvents} ev)
                  </span>
                )}
              </div>
            </div>
            <div className="rounded bg-[#141414] px-2.5 py-1.5">
              <div className="text-zinc-500">TX / RX</div>
              <div className="text-white">
                {formatBytes(status.stats.bytesTx)} / {formatBytes(status.stats.bytesRx)}
              </div>
            </div>
          </div>
        )}

        {status?.lastError && (
          <div className="mt-3 flex items-center gap-2 rounded border border-amber-700/50 bg-amber-950/30 px-3 py-2 text-xs text-amber-200">
            <AlertTriangle className="h-3.5 w-3.5 shrink-0" />
            {status.lastError}
          </div>
        )}
      </section>

      {feedback && (
        <div
          className={`rounded border px-3 py-2 text-xs ${
            feedback.ok
              ? 'border-emerald-700/60 bg-emerald-950/30 text-emerald-200'
              : 'border-red-700/60 bg-red-950/40 text-red-200'
          }`}
        >
          {feedback.text}
        </div>
      )}

      {/* Global Listeners, Fallback & DoT Resolver */}
      {settings && (
        <form
          onSubmit={handleSaveSettings}
          className="space-y-3 rounded border border-[#2b2b2b] bg-[#181818] p-4"
        >
          <div className="flex items-center justify-between">
            <span className="text-xs font-semibold text-white">
              Listeners, Fallback Policy &amp; DoT Resolver
            </span>
            <label className="inline-flex cursor-pointer items-center gap-2 text-xs text-zinc-200">
              <input
                type="checkbox"
                checked={settings.enabled}
                onChange={(e) => setSettings({ ...settings, enabled: e.target.checked })}
                className="h-3.5 w-3.5 accent-[var(--accent)]"
              />
              <span>Active</span>
            </label>
          </div>

          <div className="grid gap-3 sm:grid-cols-3">
            <div>
              <label className="block text-[11px] text-zinc-400">HTTP Listen (80)</label>
              <input
                type="text"
                value={settings.httpListen}
                onChange={(e) => setSettings({ ...settings, httpListen: e.target.value })}
                className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
              />
            </div>
            <div>
              <label className="block text-[11px] text-zinc-400">TLS Listen (443 TCP)</label>
              <input
                type="text"
                value={settings.tlsListen}
                onChange={(e) => setSettings({ ...settings, tlsListen: e.target.value })}
                className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
              />
            </div>
            <div>
              <label className="block text-[11px] text-zinc-400">QUIC Listen (443 UDP)</label>
              <input
                type="text"
                value={settings.quicListen}
                onChange={(e) => setSettings({ ...settings, quicListen: e.target.value })}
                className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
              />
            </div>
          </div>

          <div className="grid gap-3 sm:grid-cols-4">
            <div>
              <label className="block text-[11px] text-zinc-400">Empty SNI Action</label>
              <select
                value={settings.emptySniAction}
                onChange={(e) => setSettings({ ...settings, emptySniAction: e.target.value })}
                className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
              >
                <option value="kestrel">kestrel (recommended default)</option>
                <option value="drop">drop (blackhole)</option>
                <option value="upstream">upstream</option>
              </select>
            </div>
            <div>
              <label className="block text-[11px] text-zinc-400">Default Policy</label>
              <select
                value={settings.defaultPolicy}
                onChange={(e) => setSettings({ ...settings, defaultPolicy: e.target.value })}
                className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
              >
                <option value="kestrel">kestrel (recommended default — Admin/DoH)</option>
                <option value="drop">drop</option>
                <option value="upstream">upstream</option>
                <option value="dynamic_sni">dynamic_sni ($sni:443 — open proxy risk)</option>
              </select>
            </div>
            <div>
              <label className="block text-[11px] text-zinc-400">DNS Resolver (for SNI/Tunnels)</label>
              <select
                value={settings.resolverMode}
                onChange={(e) => setSettings({ ...settings, resolverMode: e.target.value })}
                className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
              >
                <option value="cloudflare_dot">Cloudflare DoT (1.1.1.1:853)</option>
                <option value="google_dot">Google DoT (8.8.8.8:853)</option>
                <option value="custom_udp">Custom UDP/TCP</option>
              </select>
            </div>
            <div className="flex items-end gap-2">
              <button
                type="button"
                onClick={() => setSettings({ ...settings, resolverIpv6: !settings.resolverIpv6 })}
                className={`rounded border px-2.5 py-1.5 text-xs ${
                  settings.resolverIpv6
                    ? 'border-[var(--accent)] bg-[var(--accent)] text-[var(--accent-fg)]'
                    : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400'
                }`}
              >
                IPv6: {settings.resolverIpv6 ? 'On' : 'Off'}
              </button>
              <button
                type="submit"
                className="inline-flex flex-1 items-center justify-center gap-1 rounded bg-[var(--accent)] px-3 py-1.5 text-xs font-semibold text-[var(--accent-fg)] hover:bg-[var(--accent-hover)]"
              >
                <Save className="h-3.5 w-3.5" />
                Apply
              </button>
            </div>
          </div>

          {(settings.defaultPolicy === 'upstream' || settings.emptySniAction === 'upstream') && (
            <div className="grid gap-3 sm:grid-cols-2">
              {settings.emptySniAction === 'upstream' && (
                <div>
                  <label className="block text-[11px] text-zinc-400">Empty SNI Target</label>
                  <input
                    type="text"
                    value={settings.emptySniTarget ?? ''}
                    onChange={(e) => setSettings({ ...settings, emptySniTarget: e.target.value })}
                    placeholder="127.0.0.1:9"
                    className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>
              )}
              {settings.defaultPolicy === 'upstream' && (
                <div>
                  <label className="block text-[11px] text-zinc-400">Default Target</label>
                  <input
                    type="text"
                    value={settings.defaultTarget ?? ''}
                    onChange={(e) => setSettings({ ...settings, defaultTarget: e.target.value })}
                    placeholder="127.0.0.1:8443"
                    className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>
              )}
            </div>
          )}

          {/* Adaptive 3-Tier Auth, Subnets & Alt-Port (Collapsed by default) */}
          <div className="border-t border-[#2b2b2b] pt-3">
            <button
              type="button"
              onClick={() => setAdvancedAuthOpen((v) => !v)}
              className="flex w-full items-center justify-between rounded border border-[#2b2b2b] bg-[#141414] px-3 py-2 text-left text-xs text-zinc-300 hover:border-[#3c3c3c] hover:text-white"
            >
              <span className="flex items-center gap-2 font-medium">
                {advancedAuthOpen ? (
                  <ChevronDown className="h-3.5 w-3.5 text-zinc-400" />
                ) : (
                  <ChevronRight className="h-3.5 w-3.5 text-zinc-400" />
                )}
                Advanced: 3-Tier Auth, IPv4/IPv6 Subnets &amp; Alt-Port (DNS HTTPS)
              </span>
              <span className="font-mono text-[10px] text-zinc-500">
                {[
                  settings.ipv4Subnet ? `v4:${settings.ipv4Subnet}` : null,
                  settings.ipv6HmacPrefix ? `v6:${settings.ipv6HmacPrefix}` : null,
                  settings.altTlsListen || settings.altQuicListen ? 'alt-port' : null,
                  settings.ipv6HmacSecret ? 'HMAC' : null,
                ]
                  .filter(Boolean)
                  .join(' · ') || 'not configured'}
              </span>
            </button>

            {advancedAuthOpen && (
              <div className="mt-3 space-y-3 rounded border border-[#2b2b2b] bg-[#141414]/60 p-3">
                <div className="flex flex-wrap items-center justify-between gap-2 text-[11px] text-zinc-400">
                  <span>
                    Used only for routes with <span className="text-white">Auth Required</span> &amp; the DNS{' '}
                    <span className="font-mono text-zinc-200">HTTPS / SNI Proxy Target</span> node.
                  </span>
                  <span className="font-mono text-[10px] text-zinc-500">
                    {(settings.ipv6HmacPrefix || '2a12:bec4:1bb0:dfc::/64').split('/')[0].replace(/::$/, '')}:
                    {(settings.ipv6IidTopFixedValue || '67').padStart(2, '0')}HH:HHHH:HHHH:HH
                    {(settings.ipv6IidBottomFixedValue || '67').padStart(2, '0')} (
                    {Math.max(4, 64 - (settings.ipv6IidTopFixedBits ?? 8) - (settings.ipv6IidBottomFixedBits ?? 8))}
                    b hash)
                  </span>
                </div>

                <div className="grid gap-3 sm:grid-cols-4">
                  <div>
                    <label className="block text-[11px] text-zinc-400">Alt-TLS Listen (Safari/FF port)</label>
                    <input
                      type="text"
                      value={settings.altTlsListen ?? ''}
                      onChange={(e) => setSettings({ ...settings, altTlsListen: e.target.value })}
                      placeholder="0.0.0.0:23443"
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Alt-QUIC Listen (UDP)</label>
                    <input
                      type="text"
                      value={settings.altQuicListen ?? ''}
                      onChange={(e) => setSettings({ ...settings, altQuicListen: e.target.value })}
                      placeholder="0.0.0.0:23443"
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">IPv4 Subnet (CIDR for A / ipv4hint)</label>
                    <input
                      type="text"
                      value={settings.ipv4Subnet ?? ''}
                      onChange={(e) => setSettings({ ...settings, ipv4Subnet: e.target.value })}
                      placeholder="198.51.100.0/24 or x.x.x.x/32"
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">IPv4 CGNAT Mask (24..32)</label>
                    <input
                      type="number"
                      min={24}
                      max={32}
                      value={settings.ipv4CgnatPrefixLen ?? 32}
                      onChange={(e) =>
                        setSettings({ ...settings, ipv4CgnatPrefixLen: Number(e.target.value) })
                      }
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                </div>

                <div className="grid gap-3 sm:grid-cols-6">
                  <div className="sm:col-span-2">
                    <label className="block text-[11px] text-zinc-400">IPv6 Prefix (/64)</label>
                    <input
                      type="text"
                      value={settings.ipv6HmacPrefix ?? ''}
                      onChange={(e) => setSettings({ ...settings, ipv6HmacPrefix: e.target.value })}
                      placeholder="2a12:bec4:1bb0:dfc::/64"
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Top Fixed Bits</label>
                    <input
                      type="number"
                      min={0}
                      max={56}
                      value={settings.ipv6IidTopFixedBits ?? 8}
                      onChange={(e) =>
                        setSettings({ ...settings, ipv6IidTopFixedBits: Number(e.target.value) })
                      }
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Top Hex Value</label>
                    <input
                      type="text"
                      value={settings.ipv6IidTopFixedValue ?? '67'}
                      onChange={(e) =>
                        setSettings({ ...settings, ipv6IidTopFixedValue: e.target.value })
                      }
                      placeholder="67"
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Bottom Fixed Bits</label>
                    <input
                      type="number"
                      min={0}
                      max={56}
                      value={settings.ipv6IidBottomFixedBits ?? 8}
                      onChange={(e) =>
                        setSettings({ ...settings, ipv6IidBottomFixedBits: Number(e.target.value) })
                      }
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Bottom Hex Value</label>
                    <input
                      type="text"
                      value={settings.ipv6IidBottomFixedValue ?? '67'}
                      onChange={(e) =>
                        setSettings({ ...settings, ipv6IidBottomFixedValue: e.target.value })
                      }
                      placeholder="67"
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
                    />
                  </div>
                </div>

                <div className="grid gap-3 sm:grid-cols-6">
                  <div className="sm:col-span-3">
                    <label className="block text-[11px] text-zinc-400">HMAC Secret (hex/string)</label>
                    <div className="mt-1 flex gap-1.5">
                      <input
                        type="password"
                        value={settings.ipv6HmacSecret ?? ''}
                        onChange={(e) =>
                          setSettings({ ...settings, ipv6HmacSecret: e.target.value })
                        }
                        placeholder="Shared secret for IPv6 HMAC & IPv4 subnet hash"
                        className="w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white"
                      />
                      <button
                        type="button"
                        onClick={generateHmacSecret}
                        className="shrink-0 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1 text-xs text-zinc-200 hover:border-white"
                      >
                        Gen
                      </button>
                    </div>
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Bucket Window (s)</label>
                    <input
                      type="number"
                      min={60}
                      max={86400}
                      value={settings.ipv6WindowSecs ?? 3600}
                      onChange={(e) =>
                        setSettings({ ...settings, ipv6WindowSecs: Number(e.target.value) })
                      }
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Sliding TTL (s)</label>
                    <input
                      type="number"
                      min={10}
                      max={86400}
                      value={settings.slidingExtendSecs ?? 300}
                      onChange={(e) =>
                        setSettings({ ...settings, slidingExtendSecs: Number(e.target.value) })
                      }
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Max Whitelist</label>
                    <input
                      type="number"
                      min={64}
                      max={1000000}
                      value={settings.maxAllowedEntries ?? 65536}
                      onChange={(e) =>
                        setSettings({ ...settings, maxAllowedEntries: Number(e.target.value) })
                      }
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
                    />
                  </div>
                </div>

                <div className="flex flex-wrap gap-2">
                  <button
                    type="button"
                    onClick={() =>
                      setSettings({
                        ...settings,
                        defaultDynamicRequireAuth: !(settings.defaultDynamicRequireAuth ?? true),
                      })
                    }
                    className={`rounded border px-2.5 py-1 text-xs ${
                      (settings.defaultDynamicRequireAuth ?? true)
                        ? 'border-[var(--accent)] bg-[var(--accent)]/20 text-white'
                        : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400'
                    }`}
                  >
                    Default Dynamic Require Auth:{' '}
                    {(settings.defaultDynamicRequireAuth ?? true) ? 'On' : 'Off'}
                  </button>
                  <button
                    type="button"
                    onClick={() =>
                      setSettings({
                        ...settings,
                        altPortGrantsAuth: !(settings.altPortGrantsAuth ?? false),
                      })
                    }
                    className={`rounded border px-2.5 py-1 text-xs ${
                      settings.altPortGrantsAuth
                        ? 'border-amber-600/60 bg-amber-950/30 text-amber-200'
                        : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400'
                    }`}
                  >
                    Tier 3 Alt-Port Grants Auth: {settings.altPortGrantsAuth ? 'On' : 'Off'}
                  </button>
                  <button
                    type="button"
                    onClick={() =>
                      setSettings({
                        ...settings,
                        ipv4HmacAuth: !(settings.ipv4HmacAuth ?? false),
                      })
                    }
                    className={`rounded border px-2.5 py-1 text-xs ${
                      settings.ipv4HmacAuth
                        ? 'border-amber-600/60 bg-amber-950/30 text-amber-200'
                        : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400'
                    }`}
                  >
                    IPv4 Subnet HMAC Auth: {settings.ipv4HmacAuth ? 'On' : 'Off'}
                  </button>
                </div>
              </div>
            )}
          </div>
        </form>
      )}

      {/* Add / Edit SNI Route */}
      <form
        onSubmit={handleSubmitRoute}
        className="space-y-3 rounded border border-[#2b2b2b] bg-[#181818] p-4"
      >
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex flex-wrap items-center gap-2">
            <span className="text-xs font-semibold text-white">
              {editingId ? 'Edit SNI Rule' : 'Add SNI Rule'}
            </span>
            <div className="flex flex-wrap gap-1.5">
              <button
                type="button"
                onClick={() => applyRoutePreset('nginx')}
                className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-0.5 text-[11px] text-zinc-300 hover:border-[var(--accent)] hover:text-white"
              >
                Preset: NGINX IPv6
              </button>
              <button
                type="button"
                onClick={() => applyRoutePreset('tor')}
                className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-0.5 text-[11px] text-zinc-300 hover:border-[var(--accent)] hover:text-white"
              >
                Preset: Tor (.onion)
              </button>
              <button
                type="button"
                onClick={() => applyRoutePreset('kestrel')}
                className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-0.5 text-[11px] text-zinc-300 hover:border-[var(--accent)] hover:text-white"
              >
                Preset: Admin / DoH
              </button>
              <button
                type="button"
                onClick={() => applyRoutePreset('dynamic')}
                className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-0.5 text-[11px] text-zinc-300 hover:border-[var(--accent)] hover:text-white"
              >
                Preset: Dynamic SNI (Auth)
              </button>
            </div>
          </div>
          {editingId && (
            <button
              type="button"
              onClick={resetForm}
              className="inline-flex items-center gap-1 text-xs text-zinc-400 hover:text-white"
            >
              <X className="h-3.5 w-3.5" /> Cancel
            </button>
          )}
        </div>

        <div className="grid gap-3 sm:grid-cols-12">
          <div className="sm:col-span-3">
            <div className="flex items-center justify-between gap-2">
              <label className="text-[11px] text-zinc-400">
                {matchType === 'list' ? 'Virtual Domain List' : 'Pattern (Regex or .domain)'}
              </label>
              <div className="inline-flex overflow-hidden rounded border border-[#3c3c3c] text-[10px]">
                <button
                  type="button"
                  onClick={() => setMatchType('pattern')}
                  className={`px-1.5 py-0.5 ${
                    matchType === 'pattern'
                      ? 'bg-[var(--accent)] font-medium text-[var(--accent-fg)]'
                      : 'bg-[#1e1e1e] text-zinc-400 hover:text-white'
                  }`}
                >
                  Pattern
                </button>
                <button
                  type="button"
                  onClick={() => setMatchType('list')}
                  className={`px-1.5 py-0.5 ${
                    matchType === 'list'
                      ? 'bg-[var(--accent)] font-medium text-[var(--accent-fg)]'
                      : 'bg-[#1e1e1e] text-zinc-400 hover:text-white'
                  }`}
                >
                  Domain List
                </button>
              </div>
            </div>
            {matchType === 'list' ? (
              <select
                value={domainListId}
                onChange={(e) => setDomainListId(e.target.value)}
                className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
              >
                <option value="">Select virtual domain list...</option>
                {domainLists.map((l) => (
                  <option key={l.id} value={l.id}>
                    {l.name} ({l.compiledDomainCount.toLocaleString()})
                  </option>
                ))}
              </select>
            ) : (
              <input
                type="text"
                value={pattern}
                onChange={(e) => setPattern(e.target.value)}
                placeholder=".tranny.eu.cc or \.onion$"
                className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
              />
            )}
          </div>
          <div className="sm:col-span-2">
            <label className="block text-[11px] text-zinc-400">Name</label>
            <input
              type="text"
              value={name}
              onChange={(e) => setName(e.target.value)}
              placeholder="NPM IPv6"
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-white"
            />
          </div>
          <div className="sm:col-span-2">
            <label className="block text-[11px] text-zinc-400">Mode</label>
            <select
              value={mode}
              onChange={(e) => setMode(e.target.value)}
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
            >
              <option value="direct">direct (or dynamic SNI)</option>
              <option value="socks5">socks5 (Tor / I2P)</option>
              <option value="kestrel">kestrel (Admin / DoH)</option>
              <option value="drop">drop</option>
            </select>
          </div>
          <div className="sm:col-span-3">
            <label className="block text-[11px] text-zinc-400">
              Target (empty = dynamic by SNI)
            </label>
            <input
              type="text"
              disabled={mode === 'kestrel' || mode === 'drop'}
              value={target}
              onChange={(e) => setTarget(e.target.value)}
              placeholder="[2a12:...]:443 or 127.0.0.1:9050"
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none disabled:opacity-40"
            />
          </div>
          <div className="sm:col-span-1">
            <label className="block text-[11px] text-zinc-400">Priority</label>
            <input
              type="number"
              value={priority}
              onChange={(e) => setPriority(Number(e.target.value))}
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white"
            />
          </div>
          <div className="flex items-end sm:col-span-1">
            <button
              type="submit"
              disabled={matchType === 'list' ? !domainListId.trim() : !pattern.trim()}
              className="inline-flex w-full items-center justify-center gap-1 rounded bg-[var(--accent)] px-2.5 py-1.5 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-40"
            >
              <Plus className="h-3.5 w-3.5" />
              {editingId ? 'Save' : 'Add'}
            </button>
          </div>
        </div>

        <div className="grid gap-3 border-t border-[#2b2b2b] pt-3 sm:grid-cols-4">
          <div>
            <label className="block text-[11px] text-zinc-400">Protocols</label>
            <div className="mt-1 flex gap-1.5">
              {(['http', 'tls', 'quic'] as const).map((p) => (
                <button
                  key={p}
                  type="button"
                  onClick={() => toggleProtocol(p)}
                  className={`rounded border px-2 py-1 font-mono text-[11px] uppercase ${
                    protocols.includes(p)
                      ? 'border-[var(--accent)] bg-[var(--accent)]/20 text-white'
                      : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-500'
                  }`}
                >
                  {p}
                </button>
              ))}
            </div>
          </div>
          <div>
            <label className="block text-[11px] text-zinc-400">PROXY Protocol</label>
            <select
              value={proxyProtocol}
              onChange={(e) => setProxyProtocol(e.target.value)}
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white"
            >
              <option value="none">None</option>
              <option value="v1">v1 (text)</option>
              <option value="v2">v2 (binary)</option>
            </select>
          </div>
          <div>
            <label className="block text-[11px] text-zinc-400">Outbound Bind IP (optional)</label>
            <select
              value={outboundBind}
              onChange={(e) => setOutboundBind(e.target.value)}
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white"
            >
              <option value="">auto (OS default)</option>
              {interfaceIps.map((opt) => (
                <option key={opt.ip} value={opt.ip}>
                  {opt.label}
                </option>
              ))}
            </select>
          </div>
          <div className="flex items-end justify-between gap-2">
            <label className="inline-flex cursor-pointer items-center gap-2 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1 text-xs text-zinc-200">
              <input
                type="checkbox"
                checked={enabled}
                onChange={(e) => setEnabled(e.target.checked)}
                className="h-3.5 w-3.5 accent-[var(--accent)]"
              />
              <span>Active</span>
            </label>
            <button
              type="button"
              onClick={() => setRequireAuth((v) => !v)}
              className={`rounded border px-2.5 py-1 text-xs ${
                requireAuth
                  ? 'border-[var(--accent)] bg-[var(--accent)]/20 text-white'
                  : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400'
              }`}
            >
              {requireAuth ? 'Auth Required' : 'Public'}
            </button>
            <div className="flex items-center gap-1 text-[11px] text-zinc-400">
              <span>Idle(s):</span>
              <input
                type="number"
                value={idleTimeoutSecs}
                onChange={(e) => setIdleTimeoutSecs(Number(e.target.value))}
                className="w-16 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-1.5 py-1 font-mono text-xs text-white"
              />
            </div>
          </div>
        </div>
      </form>

      {/* Rules Table */}
      <section className="overflow-hidden rounded border border-[#2b2b2b] bg-[#181818]">
        <table className="w-full text-left font-mono text-xs">
          <thead className="border-b border-[#2b2b2b] bg-[#141414] text-[11px] text-zinc-400">
            <tr>
              <th className="px-3 py-2">Prio</th>
              <th className="px-3 py-2">Name</th>
              <th className="px-3 py-2">Pattern</th>
              <th className="px-3 py-2">Protocols</th>
              <th className="px-3 py-2">Mode</th>
              <th className="px-3 py-2">Target</th>
              <th className="px-3 py-2 text-right">Actions</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-[#252526]">
            {routes.length === 0 ? (
              <tr>
                <td colSpan={7} className="px-3 py-6 text-center text-zinc-500">
                  No SNI rules yet. Requests follow Default Policy ({settings?.defaultPolicy ?? 'kestrel'}).
                </td>
              </tr>
            ) : (
              routes.map((r) => (
                <tr key={r.id} className={!r.enabled ? 'opacity-50' : 'hover:bg-[#1f1f1f]'}>
                  <td className="px-3 py-2 text-zinc-400">{r.priority}</td>
                  <td className="px-3 py-2 text-white">{r.name}</td>
                  <td className="px-3 py-2 text-[var(--accent)]">
                    {r.domainListId ? (
                      <span className="rounded border border-[var(--accent)]/40 bg-[var(--accent)]/10 px-1.5 py-0.5 text-[11px] text-white">
                        @{r.domainListName || r.domainListId}
                      </span>
                    ) : (
                      r.pattern
                    )}
                  </td>
                  <td className="px-3 py-2 text-zinc-400">{r.protocols.join(', ')}</td>
                  <td className="px-3 py-2 text-zinc-300">
                    {r.mode}
                    {r.requireAuth && (
                      <span className="ml-1.5 rounded border border-[var(--accent)]/50 bg-[var(--accent)]/15 px-1 text-[10px] text-white">
                        AUTH
                      </span>
                    )}
                  </td>
                  <td className="px-3 py-2 text-zinc-300">
                    {r.mode === 'kestrel'
                      ? 'kestrel'
                      : r.mode === 'drop'
                        ? 'drop'
                        : r.target || '<dynamic SNI>'}
                  </td>
                  <td className="px-3 py-2 text-right">
                    <div className="inline-flex items-center gap-1">
                      <button
                        type="button"
                        onClick={() => handleEditRoute(r)}
                        className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
                      >
                        <Pencil className="h-3.5 w-3.5" />
                      </button>
                      <button
                        type="button"
                        onClick={() => void handleDeleteRoute(r)}
                        className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-red-300"
                      >
                        <Trash2 className="h-3.5 w-3.5" />
                      </button>
                    </div>
                  </td>
                </tr>
              ))
            )}
          </tbody>
        </table>
      </section>

      {/* Recent Traffic Events */}
      {status && status.recentEvents.length > 0 && (
        <section className="rounded border border-[#2b2b2b] bg-[#181818] p-4">
          <div className="mb-2 flex items-center gap-2 text-xs font-semibold text-white">
            <Activity className="h-3.5 w-3.5 text-[var(--accent)]" />
            Recent SNI Connections ({status.recentEvents.length})
          </div>
          <div className="max-h-56 space-y-1 overflow-y-auto font-mono text-[11px]">
            {status.recentEvents.slice(0, 30).map((ev, idx) => (
              <div
                key={`${ev.timestampUtc}-${idx}`}
                className="flex flex-wrap items-center justify-between gap-2 rounded bg-[#141414] px-2.5 py-1 text-zinc-300"
              >
                <span>
                  <span className="text-[var(--accent)]">{ev.protocol.toUpperCase()}</span>{' '}
                  {ev.hasEch && (
                    <span className="mr-1 rounded border border-sky-700/60 bg-sky-950/40 px-1 py-0.2 text-[10px] text-sky-300">
                      ECH
                    </span>
                  )}
                  {ev.client} → <span className="text-white">{ev.serverName ?? '<empty>'}</span> →{' '}
                  {ev.target}
                </span>
                <span className="text-zinc-500">
                  [{ev.rule}] {ev.status}
                </span>
              </div>
            ))}
          </div>
        </section>
      )}
    </div>
  );
}
