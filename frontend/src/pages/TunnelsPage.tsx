import { useCallback, useEffect, useMemo, useState } from 'react';
import type { EChartsCoreOption } from 'echarts/core';
import { AlertTriangle, Pencil, Plus, RefreshCw, Search, X } from 'lucide-react';
import {
  api,
  type IngressStatusDto,
  type MetricsOverviewDto,
  type NetworkTunnelDto,
  type ServiceStatus,
} from '../api/client';
import {
  buildTelemetryBaseOption,
  EChartCard,
  formatBytesCompact,
  formatChartTime,
} from '../components/EChartCard';
import { SlideOverDrawer } from '../components/SlideOverDrawer';
import { TwoStepDeleteButton } from '../components/TwoStepDeleteButton';

interface TunnelsPageProps {
  serviceStatus: ServiceStatus | null;
}

function formatListenEndpoint(address: string, port: number): string {
  const host = address.includes(':') && !address.startsWith('[') ? `[${address}]` : address;
  return `${host}:${port}`;
}

export function TunnelsPage({ serviceStatus }: TunnelsPageProps) {
  const [tunnels, setTunnels] = useState<NetworkTunnelDto[]>([]);
  const [ingressStatus, setIngressStatus] = useState<IngressStatusDto | null>(null);
  const [metrics, setMetrics] = useState<MetricsOverviewDto | null>(null);
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [togglingId, setTogglingId] = useState<string | null>(null);
  const [feedback, setFeedback] = useState<{ ok: boolean; text: string } | null>(null);
  const [search, setSearch] = useState('');

  // Drawer + form state
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [editingId, setEditingId] = useState<string | null>(null);
  const [name, setName] = useState('');
  const [enabled, setEnabled] = useState(true);
  const [protocol, setProtocol] = useState('both');
  const [listenAddress, setListenAddress] = useState('::');
  const [listenPort, setListenPort] = useState(9339);
  const [target, setTarget] = useState('');
  const [outboundBind, setOutboundBind] = useState('');
  const [proxyProtocol, setProxyProtocol] = useState('none');
  const [connectTimeoutSecs, setConnectTimeoutSecs] = useState(5);
  const [idleTimeoutSecs, setIdleTimeoutSecs] = useState(18000);
  const [tcpNoDelay, setTcpNoDelay] = useState(true);
  const [tcpKeepAlive, setTcpKeepAlive] = useState(true);

  const interfaceIps = useMemo(() => {
    const out: { ip: string; label: string }[] = [];
    for (const iface of serviceStatus?.interfaces ?? []) {
      for (const addr of iface.addresses) {
        if (addr.scope === 'link-local') continue;
        out.push({
          ip: addr.address,
          label: `${addr.address} (${iface.name} · ${addr.scope})`,
        });
      }
    }
    return out;
  }, [serviceStatus]);

  const loadAll = useCallback(async () => {
    setLoading(true);
    try {
      const [list, st] = await Promise.all([
        api.getNetworkTunnels(),
        api.getIngressStatus(),
      ]);
      setTunnels(list);
      setIngressStatus(st);
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to load tunnels.',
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
    setProtocol('both');
    setListenAddress('::');
    setListenPort(9339);
    setTarget('');
    setOutboundBind('');
    setProxyProtocol('none');
    setConnectTimeoutSecs(5);
    setIdleTimeoutSecs(18000);
    setTcpNoDelay(true);
    setTcpKeepAlive(true);
  };

  const openCreateDrawer = () => {
    resetForm();
    setDrawerOpen(true);
  };

  const handleEdit = (t: NetworkTunnelDto) => {
    setEditingId(t.id);
    setName(t.name);
    setEnabled(t.enabled);
    setProtocol(t.protocol);
    setListenAddress(t.listenAddress);
    setListenPort(t.listenPort);
    setTarget(t.target);
    setOutboundBind(t.outboundBind ?? '');
    setProxyProtocol(t.proxyProtocol);
    setConnectTimeoutSecs(t.connectTimeoutSecs);
    setIdleTimeoutSecs(t.idleTimeoutSecs);
    setTcpNoDelay(t.tcpNoDelay);
    setTcpKeepAlive(t.tcpKeepAlive);
    setDrawerOpen(true);
  };

  const closeDrawer = () => {
    setDrawerOpen(false);
    resetForm();
  };

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!target.trim()) return;
    setSaving(true);
    setFeedback(null);
    try {
      const payload = {
        name: name.trim() || `${listenAddress}:${listenPort} -> ${target.trim()}`,
        enabled,
        protocol,
        listenAddress: listenAddress.trim() || '::',
        listenPort,
        target: target.trim(),
        outboundBind: outboundBind.trim() || null,
        proxyProtocol,
        connectTimeoutSecs,
        idleTimeoutSecs,
        tcpNoDelay,
        tcpKeepAlive,
      };
      if (editingId) {
        await api.updateNetworkTunnel(editingId, payload);
        setFeedback({ ok: true, text: 'Tunnel updated and reconciled.' });
      } else {
        await api.createNetworkTunnel(payload);
        setFeedback({ ok: true, text: 'Tunnel created and started.' });
      }
      closeDrawer();
      await loadAll();
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save tunnel.',
      });
    } finally {
      setSaving(false);
    }
  };

  const handleToggleEnabled = async (t: NetworkTunnelDto) => {
    setTogglingId(t.id);
    setFeedback(null);
    try {
      await api.updateNetworkTunnel(t.id, {
        name: t.name,
        enabled: !t.enabled,
        protocol: t.protocol,
        listenAddress: t.listenAddress,
        listenPort: t.listenPort,
        target: t.target,
        outboundBind: t.outboundBind ?? null,
        proxyProtocol: t.proxyProtocol,
        connectTimeoutSecs: t.connectTimeoutSecs,
        idleTimeoutSecs: t.idleTimeoutSecs,
        tcpNoDelay: t.tcpNoDelay,
        tcpKeepAlive: t.tcpKeepAlive,
      });
      await loadAll();
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to toggle tunnel state.',
      });
    } finally {
      setTogglingId(null);
    }
  };

  const handleDelete = async (t: NetworkTunnelDto) => {
    setFeedback(null);
    try {
      await api.deleteNetworkTunnel(t.id);
      if (editingId === t.id) closeDrawer();
      await loadAll();
      setFeedback({ ok: true, text: `Deleted tunnel '${t.name}'.` });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete tunnel.',
      });
    }
  };

  const filteredTunnels = useMemo(() => {
    const q = search.trim().toLowerCase();
    if (!q) return tunnels;
    return tunnels.filter((t) => {
      const hay = `${t.name} ${t.protocol} ${t.listenAddress} ${t.listenPort} ${t.target} ${t.outboundBind ?? ''}`.toLowerCase();
      return hay.includes(q);
    });
  }, [tunnels, search]);

  const activeConfiguredCount = useMemo(
    () => tunnels.filter((t) => t.enabled).length,
    [tunnels],
  );

  const chartOptions = useMemo(() => {
    const history = metrics?.history ?? [];
    const labels = history.map((p) => formatChartTime(p.timestampUtc));

    const sessionsOption: EChartsCoreOption = {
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
          name: 'UDP',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => p.ingressActiveUdp),
          lineStyle: { width: 2, color: '#a78bfa' },
          areaStyle: { color: 'rgba(167, 139, 250, 0.15)' },
        },
      ],
    };

    const throughputOption: EChartsCoreOption = {
      ...buildTelemetryBaseOption(labels),
      series: [
        {
          name: 'RX KB/s',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => Number((p.ingressRxBytesPerSec / 1024).toFixed(2))),
          lineStyle: { width: 2, color: '#34d399' },
          areaStyle: { color: 'rgba(52, 211, 153, 0.15)' },
        },
        {
          name: 'TX KB/s',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: history.map((p) => Number((p.ingressTxBytesPerSec / 1024).toFixed(2))),
          lineStyle: { width: 2, color: '#60a5fa' },
          areaStyle: { color: 'rgba(96, 165, 250, 0.13)' },
        },
      ],
    };

    return { sessionsOption, throughputOption };
  }, [metrics]);

  const currentMetric = metrics?.current;
  const tcpSessions = currentMetric?.ingressActiveTcp ?? ingressStatus?.stats.activeTcpConns ?? 0;
  const udpFlows = currentMetric?.ingressActiveUdp ?? ingressStatus?.stats.activeUdpSessions ?? 0;
  const rxRate = currentMetric?.ingressRxBytesPerSec ?? 0;
  const txRate = currentMetric?.ingressTxBytesPerSec ?? 0;

  return (
    <main className="flex-1 space-y-5 overflow-y-auto bg-[#1e1e1e] p-4 sm:p-6">
      {/* Live Telemetry */}
      <section className="ui-card-elevated p-4">
        <div className="flex flex-wrap items-baseline justify-between gap-2 border-b border-[#2b2b2b] pb-2.5">
          <div>
            <h2 className="text-xs font-semibold text-white">Live Telemetry</h2>
            <p className="mt-0.5 text-[11px] text-zinc-400">
              Raw TCP / UDP forwarding across host interfaces (targets resolved via DoT).
            </p>
          </div>
          <div className="font-mono text-[11px] text-zinc-400">
            Active Tunnels: {ingressStatus?.stats.activeTunnels ?? 0} · TCP Sessions: {tcpSessions} · UDP Flows: {udpFlows}
          </div>
        </div>

        <div className="mt-3.5 grid grid-cols-1 gap-4 lg:grid-cols-2">
          <EChartCard
            title="Tunnel Sessions"
            subtitle={`${tcpSessions} TCP · ${udpFlows} UDP`}
            option={chartOptions.sessionsOption}
            heightClass="h-36"
          />
          <EChartCard
            title="Tunnel Throughput (RX / TX)"
            subtitle={`RX ${formatBytesCompact(rxRate)}/s · TX ${formatBytesCompact(txRate)}/s`}
            option={chartOptions.throughputOption}
            heightClass="h-36"
          />
        </div>

        {ingressStatus?.lastError && (
          <div className="mt-3 flex items-center gap-2 rounded border border-amber-700/50 bg-amber-950/30 px-3 py-2 text-xs text-amber-200">
            <AlertTriangle className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
            {ingressStatus.lastError}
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

      {/* Toolbar */}
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div className="flex flex-wrap items-center gap-3">
          <div className="relative w-full sm:w-72">
            <Search
              className="pointer-events-none absolute left-2.5 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-zinc-400"
              aria-hidden="true"
            />
            <input
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Filter tunnels by name, listen, target..."
              aria-label="Filter tunnels"
              className="ui-input pl-8 pr-7"
            />
            {search && (
              <button
                type="button"
                onClick={() => setSearch('')}
                aria-label="Clear filter"
                className="btn-icon absolute right-1 top-1/2 -translate-y-1/2 p-0.5"
              >
                <X className="h-3 w-3" aria-hidden="true" />
              </button>
            )}
          </div>
          <span className="font-mono text-[11px] text-zinc-400">
            {tunnels.length} configured · {activeConfiguredCount} active
          </span>
        </div>

        <div className="flex items-center gap-2">
          <button
            type="button"
            onClick={() => void loadAll()}
            disabled={loading}
            className="btn-secondary"
          >
            <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} aria-hidden="true" />
            Refresh
          </button>
          <button
            type="button"
            onClick={openCreateDrawer}
            className="btn-primary"
          >
            <Plus className="h-3.5 w-3.5" aria-hidden="true" />
            Add Tunnel
          </button>
        </div>
      </div>

      {/* Tunnels Table */}
      <section className="ui-card overflow-x-auto">
        <table className="w-full min-w-[740px] text-left font-mono text-xs">
          <thead className="border-b border-[#2b2b2b] bg-[#141414] text-[11px] text-zinc-400">
            <tr>
              <th className="w-12 px-3 py-2.5 font-medium">Active</th>
              <th className="px-3 py-2.5 font-medium">Name</th>
              <th className="px-3 py-2.5 font-medium">Proto</th>
              <th className="px-3 py-2.5 font-medium">Listen</th>
              <th className="px-3 py-2.5 font-medium">Target</th>
              <th className="px-3 py-2.5 font-medium">Outbound Bind</th>
              <th className="px-3 py-2.5 font-medium">Idle</th>
              <th className="px-3 py-2.5 text-right font-medium">Actions</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-[#252526]">
            {loading && tunnels.length === 0 ? (
              <tr>
                <td colSpan={8} className="px-3 py-8 text-center text-zinc-400">
                  Loading tunnels...
                </td>
              </tr>
            ) : filteredTunnels.length === 0 ? (
              <tr>
                <td colSpan={8} className="px-3 py-8 text-center text-zinc-400">
                  {tunnels.length === 0
                    ? 'No tunnels configured yet. Click "Add Tunnel" to forward TCP/UDP traffic.'
                    : 'No tunnels match your filter.'}
                </td>
              </tr>
            ) : (
              filteredTunnels.map((t) => (
                <tr
                  key={t.id}
                  className={`transition hover:bg-[#1f1f1f] ${!t.enabled ? 'text-zinc-400 opacity-75' : ''}`}
                >
                  <td className="px-3 py-2.5">
                    <input
                      type="checkbox"
                      checked={t.enabled}
                      disabled={togglingId === t.id}
                      onChange={() => void handleToggleEnabled(t)}
                      aria-label={`Toggle ${t.name}`}
                      className="h-3.5 w-3.5 accent-[var(--accent)]"
                    />
                  </td>
                  <td className="px-3 py-2.5 font-sans font-medium text-white">{t.name}</td>
                  <td className="px-3 py-2.5 uppercase text-[var(--accent)]">{t.protocol}</td>
                  <td className="px-3 py-2.5 tabular-nums text-zinc-200">
                    {formatListenEndpoint(t.listenAddress, t.listenPort)}
                  </td>
                  <td className="px-3 py-2.5 text-zinc-200">{t.target}</td>
                  <td className="px-3 py-2.5 text-zinc-400">{t.outboundBind || 'auto'}</td>
                  <td className="px-3 py-2.5 tabular-nums text-zinc-400">{t.idleTimeoutSecs}s</td>
                  <td className="px-3 py-2.5 text-right">
                    <div className="inline-flex items-center gap-1">
                      <button
                        type="button"
                        onClick={() => handleEdit(t)}
                        title="Edit tunnel"
                        aria-label={`Edit ${t.name}`}
                        className="btn-icon"
                      >
                        <Pencil className="h-3.5 w-3.5" aria-hidden="true" />
                      </button>
                      <TwoStepDeleteButton
                        iconOnly
                        ariaLabel={`Delete ${t.name}`}
                        onConfirm={() => handleDelete(t)}
                      />
                    </div>
                  </td>
                </tr>
              ))
            )}
          </tbody>
        </table>
      </section>

      {/* Slide-over Drawer: Add / Edit Tunnel */}
      <SlideOverDrawer
        open={drawerOpen}
        title={editingId ? 'Edit Tunnel' : 'Add TCP / UDP Tunnel'}
        onClose={closeDrawer}
        footer={
          <>
            <button type="button" onClick={closeDrawer} className="btn-secondary">
              Cancel
            </button>
            <button
              type="submit"
              form="tunnel-drawer-form"
              disabled={!target.trim() || saving}
              className="btn-primary px-4"
            >
              {saving ? 'Saving...' : 'Save Tunnel'}
            </button>
          </>
        }
      >
        <form id="tunnel-drawer-form" onSubmit={(e) => void handleSubmit(e)} className="space-y-4">
          <div className="grid grid-cols-3 gap-3">
            <div className="col-span-2">
              <label htmlFor="t-name" className="block text-[11px] text-zinc-400">
                Name
              </label>
              <input
                id="t-name"
                type="text"
                value={name}
                onChange={(e) => setName(e.target.value)}
                placeholder="Brawl Stars"
                className="ui-input mt-1"
              />
            </div>
            <div>
              <label htmlFor="t-proto" className="block text-[11px] text-zinc-400">
                Protocol
              </label>
              <select
                id="t-proto"
                value={protocol}
                onChange={(e) => setProtocol(e.target.value)}
                className="ui-input mt-1 font-mono"
              >
                <option value="both">Both</option>
                <option value="tcp">TCP</option>
                <option value="udp">UDP</option>
              </select>
            </div>
          </div>

          <div className="grid grid-cols-3 gap-3">
            <div className="col-span-2">
              <label htmlFor="t-listen-ip" className="block text-[11px] text-zinc-400">
                Listen Interface / IP
              </label>
              <select
                id="t-listen-ip"
                value={listenAddress}
                onChange={(e) => setListenAddress(e.target.value)}
                className="ui-input mt-1 font-mono"
              >
                <option value="::">:: (Dual-Stack / All)</option>
                <option value="0.0.0.0">0.0.0.0 (All IPv4)</option>
                {interfaceIps.map((opt) => (
                  <option key={`in-${opt.ip}`} value={opt.ip}>
                    {opt.label}
                  </option>
                ))}
              </select>
            </div>
            <div>
              <label htmlFor="t-port" className="block text-[11px] text-zinc-400">
                Port
              </label>
              <input
                id="t-port"
                type="number"
                min={1}
                max={65535}
                value={listenPort}
                onChange={(e) => setListenPort(Number(e.target.value))}
                className="ui-input mt-1 font-mono"
              />
            </div>
          </div>

          <div>
            <label htmlFor="t-target" className="block text-[11px] text-zinc-400">
              Target (host:port or ip:port)
            </label>
            <input
              id="t-target"
              type="text"
              required
              value={target}
              onChange={(e) => setTarget(e.target.value)}
              placeholder="game.brawlstarsgame.com:9339"
              className="ui-input mt-1 font-mono"
            />
          </div>

          <div className="grid grid-cols-2 gap-3">
            <div>
              <label htmlFor="t-outbound" className="block text-[11px] text-zinc-400">
                Outbound Bind IP
              </label>
              <select
                id="t-outbound"
                value={outboundBind}
                onChange={(e) => setOutboundBind(e.target.value)}
                className="ui-input mt-1 font-mono"
              >
                <option value="">auto (OS default)</option>
                {interfaceIps.map((opt) => (
                  <option key={`out-${opt.ip}`} value={opt.ip}>
                    {opt.label}
                  </option>
                ))}
              </select>
            </div>
            <div>
              <label htmlFor="t-pp" className="block text-[11px] text-zinc-400">
                PROXY Protocol (TCP)
              </label>
              <select
                id="t-pp"
                value={proxyProtocol}
                onChange={(e) => setProxyProtocol(e.target.value)}
                className="ui-input mt-1 font-mono"
              >
                <option value="none">None</option>
                <option value="v1">v1</option>
                <option value="v2">v2</option>
              </select>
            </div>
          </div>

          <div className="grid grid-cols-2 gap-3">
            <div>
              <label htmlFor="t-idle" className="block text-[11px] text-zinc-400">
                Idle Timeout (sec)
              </label>
              <input
                id="t-idle"
                type="number"
                min={10}
                value={idleTimeoutSecs}
                onChange={(e) => setIdleTimeoutSecs(Number(e.target.value))}
                className="ui-input mt-1 font-mono"
              />
            </div>
            <div>
              <label htmlFor="t-connect" className="block text-[11px] text-zinc-400">
                Connect Timeout (sec)
              </label>
              <input
                id="t-connect"
                type="number"
                min={1}
                value={connectTimeoutSecs}
                onChange={(e) => setConnectTimeoutSecs(Number(e.target.value))}
                className="ui-input mt-1 font-mono"
              />
            </div>
          </div>

          <div className="space-y-2 border-t border-[#2b2b2b] pt-3">
            <label className="flex items-center gap-2 text-xs text-zinc-200">
              <input
                type="checkbox"
                checked={tcpNoDelay}
                onChange={(e) => setTcpNoDelay(e.target.checked)}
                className="h-3.5 w-3.5 accent-[var(--accent)]"
              />
              <span>TCP_NODELAY</span>
            </label>
            <label className="flex items-center gap-2 text-xs text-zinc-200">
              <input
                type="checkbox"
                checked={tcpKeepAlive}
                onChange={(e) => setTcpKeepAlive(e.target.checked)}
                className="h-3.5 w-3.5 accent-[var(--accent)]"
              />
              <span>TCP_KEEPALIVE</span>
            </label>
            <label className="flex items-center gap-2 text-xs text-zinc-200">
              <input
                type="checkbox"
                checked={enabled}
                onChange={(e) => setEnabled(e.target.checked)}
                className="h-3.5 w-3.5 accent-[var(--accent)]"
              />
              <span>Tunnel enabled</span>
            </label>
          </div>
        </form>
      </SlideOverDrawer>
    </main>
  );
}
