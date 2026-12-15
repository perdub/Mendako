import { useCallback, useEffect, useMemo, useState } from 'react';
import { ArrowLeftRight, Pencil, Plus, RefreshCw, Trash2, X } from 'lucide-react';
import {
  api,
  type IngressStatusDto,
  type NetworkTunnelDto,
  type ServiceStatus,
} from '../api/client';

interface TunnelsPageProps {
  serviceStatus: ServiceStatus | null;
}

export function TunnelsPage({ serviceStatus }: TunnelsPageProps) {
  const [tunnels, setTunnels] = useState<NetworkTunnelDto[]>([]);
  const [ingressStatus, setIngressStatus] = useState<IngressStatusDto | null>(null);
  const [loading, setLoading] = useState(false);
  const [feedback, setFeedback] = useState<{ ok: boolean; text: string } | null>(null);

  // Form
  const [editingId, setEditingId] = useState<string | null>(null);
  const [name, setName] = useState('');
  const [enabled, setEnabled] = useState(true);
  const [protocol, setProtocol] = useState('both');
  const [listenAddress, setListenAddress] = useState('0.0.0.0');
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

  const resetForm = () => {
    setEditingId(null);
    setName('');
    setEnabled(true);
    setProtocol('both');
    setListenAddress('0.0.0.0');
    setListenPort(9339);
    setTarget('');
    setOutboundBind('');
    setProxyProtocol('none');
    setConnectTimeoutSecs(5);
    setIdleTimeoutSecs(18000);
    setTcpNoDelay(true);
    setTcpKeepAlive(true);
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
  };

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!target.trim()) return;
    setFeedback(null);
    try {
      const payload = {
        name: name.trim() || `${listenAddress}:${listenPort} -> ${target.trim()}`,
        enabled,
        protocol,
        listenAddress: listenAddress.trim() || '0.0.0.0',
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
      resetForm();
      await loadAll();
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save tunnel.',
      });
    }
  };

  const handleDelete = async (t: NetworkTunnelDto) => {
    if (!window.confirm(`Delete tunnel '${t.name}'?`)) return;
    try {
      await api.deleteNetworkTunnel(t.id);
      if (editingId === t.id) resetForm();
      await loadAll();
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete tunnel.',
      });
    }
  };

  return (
    <div className="flex-1 space-y-5 overflow-y-auto bg-[#1e1e1e] p-6">
      <section className="flex flex-wrap items-center justify-between gap-3 rounded border border-[#2b2b2b] bg-[#181818] p-4">
        <div className="flex items-center gap-3">
          <ArrowLeftRight className="h-4 w-4 text-[var(--accent)]" />
          <div>
            <div className="text-xs font-semibold text-white">
              Raw TCP / UDP Tunnels ({tunnels.length})
            </div>
            <div className="mt-0.5 text-[11px] text-zinc-400">
              Bind incoming TCP/UDP ports on specific network interfaces and forward to IP:port or domains (resolved via DoT). Active in engine: {ingressStatus?.stats.activeTunnels ?? 0}.
            </div>
          </div>
        </div>
        <button
          type="button"
          onClick={() => void loadAll()}
          className="inline-flex items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1 text-xs text-zinc-200 hover:border-white"
        >
          <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} />
          Refresh
        </button>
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

      {ingressStatus?.lastError && (
        <div className="rounded border border-amber-700/50 bg-amber-950/30 px-3 py-2 text-xs text-amber-200">
          {ingressStatus.lastError}
        </div>
      )}

      {/* Add / Edit Tunnel */}
      <form
        onSubmit={handleSubmit}
        className="space-y-3 rounded border border-[#2b2b2b] bg-[#181818] p-4"
      >
        <div className="flex items-center justify-between">
          <span className="text-xs font-semibold text-white">
            {editingId ? 'Edit Tunnel' : 'Add TCP / UDP Tunnel'}
          </span>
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
          <div className="sm:col-span-2">
            <label className="block text-[11px] text-zinc-400">Name</label>
            <input
              type="text"
              value={name}
              onChange={(e) => setName(e.target.value)}
              placeholder="Brawl Stars"
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-white"
            />
          </div>
          <div className="sm:col-span-1">
            <label className="block text-[11px] text-zinc-400">Protocol</label>
            <select
              value={protocol}
              onChange={(e) => setProtocol(e.target.value)}
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
            >
              <option value="both">Both</option>
              <option value="tcp">TCP</option>
              <option value="udp">UDP</option>
            </select>
          </div>
          <div className="sm:col-span-3">
            <label className="block text-[11px] text-zinc-400">Listen Interface / IP</label>
            <select
              value={listenAddress}
              onChange={(e) => setListenAddress(e.target.value)}
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
            >
              <option value="0.0.0.0">0.0.0.0 (All IPv4)</option>
              <option value="::">:: (Dual-Stack / All)</option>
              {interfaceIps.map((opt) => (
                <option key={`in-${opt.ip}`} value={opt.ip}>
                  {opt.label}
                </option>
              ))}
            </select>
          </div>
          <div className="sm:col-span-1">
            <label className="block text-[11px] text-zinc-400">Port</label>
            <input
              type="number"
              min={1}
              max={65535}
              value={listenPort}
              onChange={(e) => setListenPort(Number(e.target.value))}
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
            />
          </div>
          <div className="sm:col-span-3">
            <label className="block text-[11px] text-zinc-400">Target (host:port or ip:port)</label>
            <input
              type="text"
              value={target}
              onChange={(e) => setTarget(e.target.value)}
              placeholder="game.brawlstarsgame.com:9339"
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white"
            />
          </div>
          <div className="flex items-end sm:col-span-2">
            <button
              type="submit"
              disabled={!target.trim()}
              className="inline-flex w-full items-center justify-center gap-1 rounded bg-[var(--accent)] px-3 py-1.5 text-xs font-semibold text-[var(--accent-fg)] hover:bg-[var(--accent-hover)] disabled:opacity-40"
            >
              <Plus className="h-3.5 w-3.5" />
              {editingId ? 'Update' : 'Add Tunnel'}
            </button>
          </div>
        </div>

        <div className="grid gap-3 border-t border-[#2b2b2b] pt-3 sm:grid-cols-5">
          <div className="sm:col-span-2">
            <label className="block text-[11px] text-zinc-400">
              Outbound Bind Interface / IP
            </label>
            <select
              value={outboundBind}
              onChange={(e) => setOutboundBind(e.target.value)}
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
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
            <label className="block text-[11px] text-zinc-400">PROXY Protocol (TCP)</label>
            <select
              value={proxyProtocol}
              onChange={(e) => setProxyProtocol(e.target.value)}
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white"
            >
              <option value="none">None</option>
              <option value="v1">v1</option>
              <option value="v2">v2</option>
            </select>
          </div>
          <div>
            <label className="block text-[11px] text-zinc-400">Idle Timeout (sec)</label>
            <input
              type="number"
              min={10}
              value={idleTimeoutSecs}
              onChange={(e) => setIdleTimeoutSecs(Number(e.target.value))}
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white"
            />
          </div>
          <div className="flex items-end gap-2">
            <label className="flex flex-1 cursor-pointer items-center gap-2 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1 text-xs text-zinc-200">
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
              onClick={() => setTcpNoDelay((v) => !v)}
              className={`rounded border px-2 py-1 text-[11px] ${
                tcpNoDelay
                  ? 'border-[var(--accent)] text-white'
                  : 'border-[#3c3c3c] text-zinc-500'
              }`}
              title="TCP_NODELAY"
            >
              NoDelay
            </button>
          </div>
        </div>
      </form>

      {/* Tunnels Table */}
      <section className="overflow-hidden rounded border border-[#2b2b2b] bg-[#181818]">
        <table className="w-full text-left font-mono text-xs">
          <thead className="border-b border-[#2b2b2b] bg-[#141414] text-[11px] text-zinc-400">
            <tr>
              <th className="px-3 py-2">Name</th>
              <th className="px-3 py-2">Proto</th>
              <th className="px-3 py-2">Listen</th>
              <th className="px-3 py-2">Target</th>
              <th className="px-3 py-2">Outbound Bind</th>
              <th className="px-3 py-2">Idle</th>
              <th className="px-3 py-2 text-right">Actions</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-[#252526]">
            {tunnels.length === 0 ? (
              <tr>
                <td colSpan={7} className="px-3 py-6 text-center text-zinc-500">
                  No tunnels configured yet.
                </td>
              </tr>
            ) : (
              tunnels.map((t) => (
                <tr key={t.id} className={!t.enabled ? 'opacity-50' : 'hover:bg-[#1f1f1f]'}>
                  <td className="px-3 py-2 text-white">{t.name}</td>
                  <td className="px-3 py-2 uppercase text-[var(--accent)]">{t.protocol}</td>
                  <td className="px-3 py-2 tabular-nums text-zinc-200">
                    {t.listenAddress}:{t.listenPort}
                  </td>
                  <td className="px-3 py-2 text-zinc-200">{t.target}</td>
                  <td className="px-3 py-2 text-zinc-400">{t.outboundBind || 'auto'}</td>
                  <td className="px-3 py-2 tabular-nums text-zinc-400">{t.idleTimeoutSecs}s</td>
                  <td className="px-3 py-2 text-right">
                    <div className="inline-flex items-center gap-1">
                      <button
                        type="button"
                        onClick={() => handleEdit(t)}
                        className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
                      >
                        <Pencil className="h-3.5 w-3.5" />
                      </button>
                      <button
                        type="button"
                        onClick={() => void handleDelete(t)}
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
    </div>
  );
}
