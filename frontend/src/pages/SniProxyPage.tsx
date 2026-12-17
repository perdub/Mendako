import { useCallback, useEffect, useMemo, useState } from 'react';
import type { EChartsCoreOption } from 'echarts/core';
import { AlertTriangle, Pencil, Plus, RefreshCw, Save, Search, X } from 'lucide-react';
import {
  api,
  type DomainListDto,
  type IngressSettingsDto,
  type IngressStatusDto,
  type MetricsOverviewDto,
  type ServiceStatus,
  type SniRouteDto,
} from '../api/client';
import {
  buildTelemetryBaseOption,
  EChartCard,
  formatBytesCompact,
  formatChartTime,
} from '../components/EChartCard';
import { SlideOverDrawer } from '../components/SlideOverDrawer';
import { TwoStepDeleteButton } from '../components/TwoStepDeleteButton';

interface SniProxyPageProps {
  serviceStatus: ServiceStatus | null;
}

type SniProxyTab = 'rules' | 'listeners';

export function SniProxyPage({ serviceStatus }: SniProxyPageProps) {
  const [activeTab, setActiveTab] = useState<SniProxyTab>('rules');
  const [status, setStatus] = useState<IngressStatusDto | null>(null);
  const [settings, setSettings] = useState<IngressSettingsDto | null>(null);
  const [routes, setRoutes] = useState<SniRouteDto[]>([]);
  const [domainLists, setDomainLists] = useState<DomainListDto[]>([]);
  const [metrics, setMetrics] = useState<MetricsOverviewDto | null>(null);
  const [loading, setLoading] = useState(false);
  const [savingRoute, setSavingRoute] = useState(false);
  const [savingSettings, setSavingSettings] = useState(false);
  const [togglingId, setTogglingId] = useState<string | null>(null);
  const [feedback, setFeedback] = useState<{ ok: boolean; text: string } | null>(null);
  const [rulesSearch, setRulesSearch] = useState('');

  // Slide-over drawer + route form
  const [drawerOpen, setDrawerOpen] = useState(false);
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

  useEffect(() => {
    let cancelled = false;
    const poll = async () => {
      try {
        const data = await api.getMetrics();
        if (!cancelled) setMetrics(data);
      } catch {
        // Ignore transient poll failure
      }
    };
    void poll();
    const timer = window.setInterval(() => void poll(), 2000);
    return () => {
      cancelled = true;
      window.clearInterval(timer);
    };
  }, []);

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

  const openCreateDrawer = () => {
    resetForm();
    setDrawerOpen(true);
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
    setDrawerOpen(true);
  };

  const closeDrawer = () => {
    setDrawerOpen(false);
    resetForm();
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
    setSavingRoute(true);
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
      closeDrawer();
      await loadAll();
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save SNI route.',
      });
    } finally {
      setSavingRoute(false);
    }
  };

  const handleToggleRouteEnabled = async (r: SniRouteDto) => {
    setTogglingId(r.id);
    setFeedback(null);
    try {
      await api.updateSniRoute(r.id, {
        name: r.name,
        enabled: !r.enabled,
        priority: r.priority,
        pattern: r.pattern,
        domainListId: r.domainListId ?? null,
        protocols: r.protocols.length > 0 ? r.protocols : ['http', 'tls', 'quic'],
        target: r.target ?? null,
        mode: r.mode,
        proxyProtocol: r.proxyProtocol,
        outboundBind: r.outboundBind ?? null,
        connectTimeoutSecs: r.connectTimeoutSecs,
        idleTimeoutSecs: r.idleTimeoutSecs,
        requireAuth: r.requireAuth ?? false,
      });
      await loadAll();
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to toggle rule state.',
      });
    } finally {
      setTogglingId(null);
    }
  };

  const handleDeleteRoute = async (r: SniRouteDto) => {
    setFeedback(null);
    try {
      await api.deleteSniRoute(r.id);
      if (editingId === r.id) closeDrawer();
      await loadAll();
      setFeedback({ ok: true, text: `Deleted SNI rule '${r.name || r.pattern}'.` });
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
    setSavingSettings(true);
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
    } finally {
      setSavingSettings(false);
    }
  };

  const filteredRoutes = useMemo(() => {
    const q = rulesSearch.trim().toLowerCase();
    if (!q) return routes;
    return routes.filter((r) => {
      const hay = `${r.name} ${r.pattern} ${r.domainListName ?? ''} ${r.mode} ${r.target ?? ''} ${r.protocols.join(' ')} ${r.requireAuth ? 'auth' : ''}`.toLowerCase();
      return hay.includes(q);
    });
  }, [routes, rulesSearch]);

  const chartOptions = useMemo(() => {
    const history = metrics?.history ?? [];
    const labels = history.map((p) => formatChartTime(p.timestampUtc));

    const connectionsOption: EChartsCoreOption = {
      ...buildTelemetryBaseOption(labels),
      series: [
        {
          name: 'TCP',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => p.ingressActiveTcp),
          lineStyle: { width: 2, color: '#38bdf8' },
          areaStyle: { color: 'rgba(56, 189, 248, 0.14)' },
        },
        {
          name: 'QUIC / UDP',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => p.ingressActiveUdp),
          lineStyle: { width: 2, color: '#a78bfa' },
          areaStyle: { color: 'rgba(167, 139, 250, 0.14)' },
        },
      ],
    };

    const trafficOption: EChartsCoreOption = {
      ...buildTelemetryBaseOption(labels),
      series: [
        {
          name: 'RX KB/s',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => Number((p.ingressRxBytesPerSec / 1024).toFixed(2))),
          lineStyle: { width: 2, color: '#34d399' },
          areaStyle: { color: 'rgba(52, 211, 153, 0.14)' },
        },
        {
          name: 'TX KB/s',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => Number((p.ingressTxBytesPerSec / 1024).toFixed(2))),
          lineStyle: { width: 2, color: '#60a5fa' },
          areaStyle: { color: 'rgba(96, 165, 250, 0.14)' },
        },
      ],
    };

    return { connectionsOption, trafficOption };
  }, [metrics]);

  const currentMetric = metrics?.current;
  const activeTcp = currentMetric?.ingressActiveTcp ?? status?.stats.activeTcpConns ?? 0;
  const activeUdp = currentMetric?.ingressActiveUdp ?? status?.stats.activeUdpSessions ?? 0;
  const rxRate = currentMetric?.ingressRxBytesPerSec ?? 0;
  const txRate = currentMetric?.ingressTxBytesPerSec ?? 0;

  return (
    <main className="flex-1 space-y-5 overflow-y-auto bg-[#1e1e1e] p-4 sm:p-6">
      {/* Live Telemetry */}
      <section className="ui-card-elevated p-4">
        <div className="flex flex-wrap items-center justify-between gap-3 border-b border-[#2b2b2b] pb-3">
          <div>
            <h2 className="text-xs font-semibold text-white">Live Telemetry</h2>
            <p className="mt-0.5 text-[11px] text-zinc-400">
              TCP Total: {(status?.stats.totalTcpConns ?? 0).toLocaleString()} · Traffic:{' '}
              {formatBytesCompact(status?.stats.bytesTx ?? 0)} TX /{' '}
              {formatBytesCompact(status?.stats.bytesRx ?? 0)} RX
            </p>
          </div>
          <div className="flex flex-wrap items-center gap-3">
            <span className="font-mono text-[11px] text-zinc-400">
              Active TCP: {activeTcp} · QUIC: {activeUdp} · Tunnels:{' '}
              {status?.stats.activeTunnels ?? 0} · Drops: {status?.stats.routeDrops ?? 0}
              {(status?.stats.droppedEvents ?? 0) > 0 && (
                <span className="ml-1 text-amber-300">
                  ({status?.stats.droppedEvents} ev)
                </span>
              )}
            </span>
            <div className="flex items-center gap-2">
              <button
                type="button"
                onClick={() => void api.reloadIngress().then(setStatus)}
                className="btn-secondary"
              >
                Force Reload
              </button>
              <button
                type="button"
                onClick={() => void loadAll()}
                disabled={loading}
                className="btn-secondary"
              >
                <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} aria-hidden="true" />
                Refresh
              </button>
            </div>
          </div>
        </div>

        <div className="mt-3.5 grid grid-cols-1 gap-4 lg:grid-cols-2">
          <EChartCard
            title="Active Connections"
            subtitle={`${activeTcp} TCP · ${activeUdp} QUIC`}
            option={chartOptions.connectionsOption}
            heightClass="h-36"
          />
          <EChartCard
            title="Ingress Traffic (RX / TX)"
            subtitle={`RX ${formatBytesCompact(rxRate)}/s · TX ${formatBytesCompact(txRate)}/s`}
            option={chartOptions.trafficOption}
            heightClass="h-36"
          />
        </div>

        {status?.lastError && (
          <div className="mt-3 flex items-center gap-2 rounded border border-amber-700/50 bg-amber-950/30 px-3 py-2 text-xs text-amber-200">
            <AlertTriangle className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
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

      {/* Sub-navigation Tabs */}
      <div className="flex flex-wrap items-center justify-between gap-3 border-b border-[#2b2b2b]">
        <div className="flex items-center gap-1" role="tablist" aria-label="SNI Proxy sections">
          <button
            type="button"
            role="tab"
            aria-selected={activeTab === 'rules'}
            onClick={() => setActiveTab('rules')}
            className={`border-b-2 px-3.5 py-2.5 text-xs transition ${
              activeTab === 'rules'
                ? 'border-[var(--accent)] font-semibold text-white'
                : 'border-transparent font-medium text-zinc-400 hover:text-zinc-200'
            }`}
          >
            SNI Rules
            <span className="ml-1.5 rounded bg-[#2a2d2e] px-1.5 py-0.5 font-mono text-[10px] text-zinc-300">
              {routes.length}
            </span>
          </button>
          <button
            type="button"
            role="tab"
            aria-selected={activeTab === 'listeners'}
            onClick={() => setActiveTab('listeners')}
            className={`border-b-2 px-3.5 py-2.5 text-xs transition ${
              activeTab === 'listeners'
                ? 'border-[var(--accent)] font-semibold text-white'
                : 'border-transparent font-medium text-zinc-400 hover:text-zinc-200'
            }`}
          >
            Listeners &amp; Policy
          </button>
        </div>

        <div className="pb-2 text-[11px] text-zinc-400">
          Default Policy:{' '}
          <span className="font-mono text-zinc-200">{settings?.defaultPolicy ?? 'kestrel'}</span> ·
          Empty SNI:{' '}
          <span className="font-mono text-zinc-200">{settings?.emptySniAction ?? 'kestrel'}</span>
        </div>
      </div>

      {/* TAB 1: SNI Rules */}
      {activeTab === 'rules' ? (
        <section className="space-y-3">
          <div className="flex flex-wrap items-center justify-between gap-3">
            <div className="flex flex-1 flex-wrap items-center gap-2">
              <div className="relative w-full max-w-xs">
                <Search
                  className="pointer-events-none absolute left-2.5 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-zinc-400"
                  aria-hidden="true"
                />
                <input
                  type="text"
                  value={rulesSearch}
                  onChange={(e) => setRulesSearch(e.target.value)}
                  placeholder="Filter rules by name, pattern, target..."
                  aria-label="Filter SNI rules"
                  className="ui-input pl-8 pr-7"
                />
                {rulesSearch && (
                  <button
                    type="button"
                    onClick={() => setRulesSearch('')}
                    aria-label="Clear filter"
                    className="btn-icon absolute right-1 top-1/2 -translate-y-1/2 p-0.5"
                  >
                    <X className="h-3 w-3" aria-hidden="true" />
                  </button>
                )}
              </div>
              <span className="hidden text-[11px] text-zinc-400 sm:inline">
                Evaluated by ascending priority
              </span>
            </div>

            <button type="button" onClick={openCreateDrawer} className="btn-primary px-3.5">
              <Plus className="h-3.5 w-3.5" aria-hidden="true" />
              Add SNI Rule
            </button>
          </div>

          <div className="ui-card overflow-x-auto">
            <table className="w-full min-w-[780px] text-left font-mono text-xs">
              <thead className="border-b border-[#2b2b2b] bg-[#141414] text-[11px] text-zinc-400">
                <tr>
                  <th className="w-16 px-3 py-2.5 font-medium">Active</th>
                  <th className="w-14 px-3 py-2.5 font-medium">Prio</th>
                  <th className="px-3 py-2.5 font-medium">Name</th>
                  <th className="px-3 py-2.5 font-medium">Match</th>
                  <th className="px-3 py-2.5 font-medium">Protocols</th>
                  <th className="px-3 py-2.5 font-medium">Mode</th>
                  <th className="px-3 py-2.5 font-medium">Target</th>
                  <th className="w-28 px-3 py-2.5 text-right font-medium">Actions</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-[#252526]">
                {loading && routes.length === 0 ? (
                  <tr>
                    <td colSpan={8} className="px-3 py-8 text-center text-zinc-400">
                      Loading SNI rules...
                    </td>
                  </tr>
                ) : filteredRoutes.length === 0 ? (
                  <tr>
                    <td colSpan={8} className="px-3 py-8 text-center text-zinc-400">
                      {routes.length === 0
                        ? `No SNI rules configured yet. Requests follow Default Policy (${settings?.defaultPolicy ?? 'kestrel'}).`
                        : 'No SNI rules match your filter.'}
                    </td>
                  </tr>
                ) : (
                  filteredRoutes.map((r) => (
                    <tr
                      key={r.id}
                      className={`transition hover:bg-[#1f1f1f] ${!r.enabled ? 'text-zinc-400 opacity-75' : ''}`}
                    >
                      <td className="px-3 py-2.5">
                        <input
                          type="checkbox"
                          checked={r.enabled}
                          disabled={togglingId === r.id}
                          onChange={() => void handleToggleRouteEnabled(r)}
                          aria-label={`Toggle rule ${r.name}`}
                          className="h-3.5 w-3.5 accent-[var(--accent)]"
                        />
                      </td>
                      <td className="px-3 py-2.5 tabular-nums text-zinc-400">{r.priority}</td>
                      <td className="px-3 py-2.5 font-sans font-medium text-white">{r.name}</td>
                      <td className="px-3 py-2.5 text-[var(--accent)]">
                        {r.domainListId ? (
                          <span className="rounded border border-[var(--accent)]/40 bg-[var(--accent)]/10 px-1.5 py-0.5 text-[11px] text-white">
                            @{r.domainListName || r.domainListId}
                          </span>
                        ) : (
                          r.pattern
                        )}
                      </td>
                      <td className="px-3 py-2.5 text-zinc-400">{r.protocols.join(', ')}</td>
                      <td className="px-3 py-2.5 text-zinc-300">
                        <span>{r.mode}</span>
                        {r.proxyProtocol !== 'none' && (
                          <span className="ml-1.5 rounded border border-[#3c3c3c] bg-[#141414] px-1 text-[10px] uppercase text-zinc-300">
                            PP{r.proxyProtocol}
                          </span>
                        )}
                        {r.requireAuth && (
                          <span className="ml-1.5 rounded border border-[var(--accent)]/50 bg-[var(--accent)]/15 px-1 text-[10px] text-white">
                            AUTH
                          </span>
                        )}
                      </td>
                      <td className="px-3 py-2.5 text-zinc-300">
                        {r.mode === 'kestrel'
                          ? 'kestrel'
                          : r.mode === 'drop'
                            ? 'drop'
                            : r.target || '<dynamic SNI>'}
                      </td>
                      <td className="px-3 py-2.5 text-right">
                        <div className="inline-flex items-center gap-1">
                          <button
                            type="button"
                            onClick={() => handleEditRoute(r)}
                            title="Edit rule"
                            aria-label={`Edit rule ${r.name}`}
                            className="btn-icon"
                          >
                            <Pencil className="h-3.5 w-3.5" aria-hidden="true" />
                          </button>
                          <TwoStepDeleteButton
                            iconOnly
                            ariaLabel={`Delete rule ${r.name}`}
                            onConfirm={() => handleDeleteRoute(r)}
                          />
                        </div>
                      </td>
                    </tr>
                  ))
                )}
              </tbody>
            </table>
          </div>
        </section>
      ) : (
        /* TAB 2: Listeners & Policy */
        <section>
          {!settings ? (
            <div className="ui-card p-6 text-xs text-zinc-400">Loading listener settings...</div>
          ) : (
            <form onSubmit={(e) => void handleSaveSettings(e)} className="space-y-4">
              <div className="ui-card space-y-4 p-5">
                <div className="flex flex-wrap items-center justify-between gap-3 border-b border-[#2b2b2b] pb-3">
                  <div>
                    <h3 className="text-xs font-semibold text-white">
                      Listeners, Fallback Policy &amp; DoT Resolver
                    </h3>
                    <p className="mt-0.5 text-[11px] text-zinc-400">
                      Bind addresses for HTTP/TLS/QUIC ingress and default handling when no SNI rule matches.
                    </p>
                  </div>
                  <label className="inline-flex items-center gap-2 text-xs text-zinc-200">
                    <input
                      type="checkbox"
                      checked={settings.enabled}
                      onChange={(e) => setSettings({ ...settings, enabled: e.target.checked })}
                      className="h-3.5 w-3.5 accent-[var(--accent)]"
                    />
                    <span>Ingress Active</span>
                  </label>
                </div>

                <div className="grid gap-3 sm:grid-cols-3">
                  <div>
                    <label htmlFor="sni-http-listen" className="block text-[11px] text-zinc-400">
                      HTTP Listen (80)
                    </label>
                    <input
                      id="sni-http-listen"
                      type="text"
                      value={settings.httpListen}
                      onChange={(e) => setSettings({ ...settings, httpListen: e.target.value })}
                      className="ui-input mt-1 font-mono"
                    />
                  </div>
                  <div>
                    <label htmlFor="sni-tls-listen" className="block text-[11px] text-zinc-400">
                      TLS Listen (443 TCP)
                    </label>
                    <input
                      id="sni-tls-listen"
                      type="text"
                      value={settings.tlsListen}
                      onChange={(e) => setSettings({ ...settings, tlsListen: e.target.value })}
                      className="ui-input mt-1 font-mono"
                    />
                  </div>
                  <div>
                    <label htmlFor="sni-quic-listen" className="block text-[11px] text-zinc-400">
                      QUIC Listen (443 UDP)
                    </label>
                    <input
                      id="sni-quic-listen"
                      type="text"
                      value={settings.quicListen}
                      onChange={(e) => setSettings({ ...settings, quicListen: e.target.value })}
                      className="ui-input mt-1 font-mono"
                    />
                  </div>
                </div>

                <div className="grid gap-3 sm:grid-cols-4">
                  <div>
                    <label htmlFor="sni-empty-action" className="block text-[11px] text-zinc-400">
                      Empty SNI Action
                    </label>
                    <select
                      id="sni-empty-action"
                      value={settings.emptySniAction}
                      onChange={(e) => setSettings({ ...settings, emptySniAction: e.target.value })}
                      className="ui-input mt-1 font-mono"
                    >
                      <option value="kestrel">kestrel (recommended default)</option>
                      <option value="drop">drop (blackhole)</option>
                      <option value="upstream">upstream</option>
                    </select>
                  </div>
                  <div>
                    <label htmlFor="sni-default-policy" className="block text-[11px] text-zinc-400">
                      Default Policy
                    </label>
                    <select
                      id="sni-default-policy"
                      value={settings.defaultPolicy}
                      onChange={(e) => setSettings({ ...settings, defaultPolicy: e.target.value })}
                      className="ui-input mt-1 font-mono"
                    >
                      <option value="kestrel">kestrel (Admin/DoH)</option>
                      <option value="drop">drop</option>
                      <option value="upstream">upstream</option>
                      <option value="dynamic_sni">dynamic_sni ($sni:443)</option>
                    </select>
                  </div>
                  <div>
                    <label htmlFor="sni-resolver" className="block text-[11px] text-zinc-400">
                      DNS Resolver (SNI / Tunnels)
                    </label>
                    <select
                      id="sni-resolver"
                      value={settings.resolverMode}
                      onChange={(e) => setSettings({ ...settings, resolverMode: e.target.value })}
                      className="ui-input mt-1 font-mono"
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
                      className={`rounded border px-2.5 py-1.5 text-xs font-medium transition ${
                        settings.resolverIpv6
                          ? 'border-[var(--accent)] bg-[var(--accent)]/15 text-white'
                          : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400 hover:text-white'
                      }`}
                    >
                      IPv6: {settings.resolverIpv6 ? 'On' : 'Off'}
                    </button>
                    <button
                      type="submit"
                      disabled={savingSettings}
                      className="btn-primary flex-1"
                    >
                      <Save className="h-3.5 w-3.5" aria-hidden="true" />
                      {savingSettings ? 'Applying...' : 'Apply'}
                    </button>
                  </div>
                </div>

                {(settings.defaultPolicy === 'upstream' || settings.emptySniAction === 'upstream') && (
                  <div className="grid gap-3 border-t border-[#2b2b2b] pt-3 sm:grid-cols-2">
                    {settings.emptySniAction === 'upstream' && (
                      <div>
                        <label className="block text-[11px] text-zinc-400">Empty SNI Target</label>
                        <input
                          type="text"
                          value={settings.emptySniTarget ?? ''}
                          onChange={(e) => setSettings({ ...settings, emptySniTarget: e.target.value })}
                          placeholder="127.0.0.1:9"
                          className="ui-input mt-1 font-mono"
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
                          className="ui-input mt-1 font-mono"
                        />
                      </div>
                    )}
                  </div>
                )}
              </div>

              {/* 3-Tier Auth & Subnets */}
              <div className="ui-card space-y-4 p-5">
                <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#2b2b2b] pb-3">
                  <div>
                    <h3 className="text-xs font-semibold text-white">
                      3-Tier Auth, IPv4/IPv6 Subnets &amp; Alt-Port (DNS HTTPS)
                    </h3>
                    <p className="mt-0.5 text-[11px] text-zinc-400">
                      Used for routes with <span className="text-white">Auth Required</span> &amp; DNS{' '}
                      <span className="font-mono text-zinc-200">HTTPS / SNI Proxy Target</span>.
                    </p>
                  </div>
                  <span className="rounded bg-[#141414] px-2 py-1 font-mono text-[10px] text-zinc-400">
                    {(settings.ipv6HmacPrefix || '2a12:bec4:1bb0:dfc::/64').split('/')[0].replace(/::$/, '')}:
                    {(settings.ipv6IidTopFixedValue || '67').padStart(2, '0')}HH:HHHH:HHHH:HH
                    {(settings.ipv6IidBottomFixedValue || '67').padStart(2, '0')} (
                    {Math.max(4, 64 - (settings.ipv6IidTopFixedBits ?? 8) - (settings.ipv6IidBottomFixedBits ?? 8))}
                    b hash)
                  </span>
                </div>

                <div className="grid gap-3 sm:grid-cols-4">
                  <div>
                    <label className="block text-[11px] text-zinc-400">Alt-TLS Listen</label>
                    <input
                      type="text"
                      value={settings.altTlsListen ?? ''}
                      onChange={(e) => setSettings({ ...settings, altTlsListen: e.target.value })}
                      placeholder="[::]:23443"
                      className="ui-input mt-1 font-mono"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Alt-QUIC Listen</label>
                    <input
                      type="text"
                      value={settings.altQuicListen ?? ''}
                      onChange={(e) => setSettings({ ...settings, altQuicListen: e.target.value })}
                      placeholder="[::]:23443"
                      className="ui-input mt-1 font-mono"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">IPv4 Subnet (CIDR)</label>
                    <input
                      type="text"
                      value={settings.ipv4Subnet ?? ''}
                      onChange={(e) => setSettings({ ...settings, ipv4Subnet: e.target.value })}
                      placeholder="198.51.100.0/24"
                      className="ui-input mt-1 font-mono"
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
                      className="ui-input mt-1 font-mono"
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
                      className="ui-input mt-1 font-mono"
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
                      className="ui-input mt-1 font-mono"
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
                      className="ui-input mt-1 font-mono"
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
                      className="ui-input mt-1 font-mono"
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
                      className="ui-input mt-1 font-mono"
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
                        className="ui-input font-mono"
                      />
                      <button
                        type="button"
                        onClick={generateHmacSecret}
                        className="btn-secondary shrink-0"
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
                      className="ui-input mt-1 font-mono"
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
                      className="ui-input mt-1 font-mono"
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
                      className="ui-input mt-1 font-mono"
                    />
                  </div>
                </div>

                <div className="flex flex-wrap items-center justify-between gap-3 border-t border-[#2b2b2b] pt-3">
                  <div className="flex flex-wrap gap-2">
                    <button
                      type="button"
                      onClick={() =>
                        setSettings({
                          ...settings,
                          defaultDynamicRequireAuth: !(settings.defaultDynamicRequireAuth ?? true),
                        })
                      }
                      className={`rounded border px-2.5 py-1 text-xs font-medium transition ${
                        (settings.defaultDynamicRequireAuth ?? true)
                          ? 'border-[var(--accent)] bg-[var(--accent)]/15 text-white'
                          : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400 hover:text-white'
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
                      className={`rounded border px-2.5 py-1 text-xs font-medium transition ${
                        settings.altPortGrantsAuth
                          ? 'border-amber-600/60 bg-amber-950/30 text-amber-200'
                          : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400 hover:text-white'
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
                      className={`rounded border px-2.5 py-1 text-xs font-medium transition ${
                        settings.ipv4HmacAuth
                          ? 'border-amber-600/60 bg-amber-950/30 text-amber-200'
                          : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-400 hover:text-white'
                      }`}
                    >
                      IPv4 Subnet HMAC Auth: {settings.ipv4HmacAuth ? 'On' : 'Off'}
                    </button>
                  </div>

                  <button type="submit" disabled={savingSettings} className="btn-primary">
                    <Save className="h-3.5 w-3.5" aria-hidden="true" />
                    {savingSettings ? 'Saving...' : 'Save Settings'}
                  </button>
                </div>
              </div>
            </form>
          )}
        </section>
      )}

      {/* Slide-over Drawer: Add / Edit SNI Rule */}
      <SlideOverDrawer
        open={drawerOpen}
        title={editingId ? 'Edit SNI Rule' : 'Add SNI Rule'}
        onClose={closeDrawer}
        footer={
          <>
            <button type="button" onClick={closeDrawer} className="btn-secondary">
              Cancel
            </button>
            <button
              type="submit"
              form="sni-rule-drawer-form"
              disabled={
                savingRoute ||
                (matchType === 'list' ? !domainListId.trim() : !pattern.trim())
              }
              className="btn-primary px-4"
            >
              {savingRoute ? 'Saving...' : 'Save Rule'}
            </button>
          </>
        }
      >
        <form id="sni-rule-drawer-form" onSubmit={(e) => void handleSubmitRoute(e)} className="space-y-4">
          {!editingId && (
            <div>
              <div className="mb-1.5 text-[11px] font-medium text-zinc-400">Quick Presets</div>
              <div className="flex flex-wrap gap-1.5">
                <button
                  type="button"
                  onClick={() => applyRoutePreset('nginx')}
                  className="btn-secondary px-2 py-1 text-[11px]"
                >
                  NGINX IPv6
                </button>
                <button
                  type="button"
                  onClick={() => applyRoutePreset('tor')}
                  className="btn-secondary px-2 py-1 text-[11px]"
                >
                  Tor (.onion)
                </button>
                <button
                  type="button"
                  onClick={() => applyRoutePreset('kestrel')}
                  className="btn-secondary px-2 py-1 text-[11px]"
                >
                  Admin / DoH
                </button>
                <button
                  type="button"
                  onClick={() => applyRoutePreset('dynamic')}
                  className="btn-secondary px-2 py-1 text-[11px]"
                >
                  Dynamic SNI (Auth)
                </button>
              </div>
            </div>
          )}

          <div className="grid grid-cols-3 gap-3">
            <div className="col-span-2">
              <label htmlFor="f-name" className="block text-[11px] text-zinc-400">
                Rule Name
              </label>
              <input
                id="f-name"
                type="text"
                value={name}
                onChange={(e) => setName(e.target.value)}
                placeholder="NPM IPv6"
                className="ui-input mt-1"
              />
            </div>
            <div>
              <label htmlFor="f-prio" className="block text-[11px] text-zinc-400">
                Priority
              </label>
              <input
                id="f-prio"
                type="number"
                value={priority}
                onChange={(e) => setPriority(Number(e.target.value))}
                className="ui-input mt-1 font-mono"
              />
            </div>
          </div>

          <div>
            <div className="flex items-center justify-between">
              <label className="text-[11px] text-zinc-400">
                {matchType === 'list' ? 'Virtual Domain List' : 'Match Condition (Regex or .domain)'}
              </label>
              <div className="inline-flex overflow-hidden rounded border border-[#3c3c3c] text-[10px]">
                <button
                  type="button"
                  onClick={() => setMatchType('pattern')}
                  className={`px-2 py-0.5 ${
                    matchType === 'pattern'
                      ? 'bg-[var(--accent)] font-medium text-[var(--accent-fg)]'
                      : 'bg-[#141414] text-zinc-400 hover:text-white'
                  }`}
                >
                  Pattern
                </button>
                <button
                  type="button"
                  onClick={() => setMatchType('list')}
                  className={`px-2 py-0.5 ${
                    matchType === 'list'
                      ? 'bg-[var(--accent)] font-medium text-[var(--accent-fg)]'
                      : 'bg-[#141414] text-zinc-400 hover:text-white'
                  }`}
                >
                  Domain List
                </button>
              </div>
            </div>
            {matchType === 'list' ? (
              <select
                aria-label="Virtual domain list"
                value={domainListId}
                onChange={(e) => setDomainListId(e.target.value)}
                className="ui-input mt-1.5 font-mono"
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
                aria-label="SNI match pattern"
                type="text"
                value={pattern}
                onChange={(e) => setPattern(e.target.value)}
                placeholder=".example.com or \.onion$"
                className="ui-input mt-1.5 font-mono"
              />
            )}
          </div>

          <div className="grid grid-cols-2 gap-3">
            <div>
              <label htmlFor="f-mode" className="block text-[11px] text-zinc-400">
                Mode
              </label>
              <select
                id="f-mode"
                value={mode}
                onChange={(e) => setMode(e.target.value)}
                className="ui-input mt-1 font-mono"
              >
                <option value="direct">direct (or dynamic SNI)</option>
                <option value="socks5">socks5 (Tor / I2P)</option>
                <option value="kestrel">kestrel (Admin / DoH)</option>
                <option value="drop">drop</option>
              </select>
            </div>
            <div>
              <label htmlFor="f-pp" className="block text-[11px] text-zinc-400">
                PROXY Protocol
              </label>
              <select
                id="f-pp"
                value={proxyProtocol}
                onChange={(e) => setProxyProtocol(e.target.value)}
                className="ui-input mt-1 font-mono"
              >
                <option value="none">None</option>
                <option value="v1">v1 (text)</option>
                <option value="v2">v2 (binary)</option>
              </select>
            </div>
          </div>

          <div>
            <label htmlFor="f-target" className="block text-[11px] text-zinc-400">
              Target (empty = dynamic by SNI)
            </label>
            <input
              id="f-target"
              type="text"
              disabled={mode === 'kestrel' || mode === 'drop'}
              value={target}
              onChange={(e) => setTarget(e.target.value)}
              placeholder="[2a12:...]:443 or 127.0.0.1:9050"
              className="ui-input mt-1 font-mono"
            />
          </div>

          <div>
            <div className="block text-[11px] text-zinc-400">Protocols</div>
            <div className="mt-1.5 flex gap-2">
              {(['http', 'tls', 'quic'] as const).map((p) => (
                <label
                  key={p}
                  className="flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#141414] px-2.5 py-1 font-mono text-[11px] uppercase text-zinc-200"
                >
                  <input
                    type="checkbox"
                    checked={protocols.includes(p)}
                    onChange={() => toggleProtocol(p)}
                    className="h-3.5 w-3.5 accent-[var(--accent)]"
                  />
                  {p}
                </label>
              ))}
            </div>
          </div>

          <div className="grid grid-cols-3 gap-3">
            <div className="col-span-2">
              <label htmlFor="f-outbound" className="block text-[11px] text-zinc-400">
                Outbound Bind IP
              </label>
              <select
                id="f-outbound"
                value={outboundBind}
                onChange={(e) => setOutboundBind(e.target.value)}
                className="ui-input mt-1 font-mono"
              >
                <option value="">auto (OS default)</option>
                {interfaceIps.map((opt) => (
                  <option key={opt.ip} value={opt.ip}>
                    {opt.label}
                  </option>
                ))}
              </select>
            </div>
            <div>
              <label htmlFor="f-idle" className="block text-[11px] text-zinc-400">
                Idle (sec)
              </label>
              <input
                id="f-idle"
                type="number"
                min={5}
                value={idleTimeoutSecs}
                onChange={(e) => setIdleTimeoutSecs(Number(e.target.value))}
                className="ui-input mt-1 font-mono"
              />
            </div>
          </div>

          <div className="space-y-2 border-t border-[#2b2b2b] pt-3">
            <label className="flex items-center gap-2 text-xs text-zinc-200">
              <input
                type="checkbox"
                checked={requireAuth}
                onChange={(e) => setRequireAuth(e.target.checked)}
                className="h-3.5 w-3.5 accent-[var(--accent)]"
              />
              <span>Require Client Auth (3-Tier / HMAC)</span>
            </label>
            <label className="flex items-center gap-2 text-xs text-zinc-200">
              <input
                type="checkbox"
                checked={enabled}
                onChange={(e) => setEnabled(e.target.checked)}
                className="h-3.5 w-3.5 accent-[var(--accent)]"
              />
              <span>Rule Active</span>
            </label>
          </div>
        </form>
      </SlideOverDrawer>
    </main>
  );
}
