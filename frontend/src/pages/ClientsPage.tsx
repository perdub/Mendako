import { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Check,
  ChevronDown,
  ChevronRight,
  Copy,
  KeyRound,
  Plus,
  RefreshCw,
  Save,
  Shield,
  Trash2,
  Users,
  X,
} from 'lucide-react';
import { api, type DnsClientDto, type DnsZoneDto } from '../api/client';

interface ClientsPageProps {
  onClientsChanged?: () => Promise<void> | void;
}

function splitLines(raw: string): string[] {
  return raw
    .split(/[\r\n,]+/)
    .map((s) => s.trim())
    .filter(Boolean);
}

export function ClientsPage({ onClientsChanged }: ClientsPageProps) {
  const [clients, setClients] = useState<DnsClientDto[]>([]);
  const [zones, setZones] = useState<DnsZoneDto[]>([]);
  const [baseDomainsText, setBaseDomainsText] = useState('');
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [mobileListOpen, setMobileListOpen] = useState(false);
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [feedback, setFeedback] = useState<{ ok: boolean; text: string } | null>(null);
  const [copiedKey, setCopiedKey] = useState<string | null>(null);

  // Quick create form
  const [newName, setNewName] = useState('');
  const [newToken, setNewToken] = useState('');

  // Selected client editor state
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [enabled, setEnabled] = useState(true);
  const [allowSniProxyAccess, setAllowSniProxyAccess] = useState(true);
  const [tokensText, setTokensText] = useState('');
  const [domainsText, setDomainsText] = useState('');
  const [cidrsText, setCidrsText] = useState('');
  const [tagsText, setTagsText] = useState('');

  const selectedClient = useMemo(
    () => clients.find((c) => c.id === selectedId) ?? null,
    [clients, selectedId],
  );

  const syncFormFromClient = useCallback((c: DnsClientDto) => {
    setName(c.name);
    setDescription(c.description);
    setEnabled(c.enabled);
    setAllowSniProxyAccess(c.allowSniProxyAccess);
    setTokensText(c.tokens.join('\n'));
    setDomainsText(c.domains.join('\n'));
    setCidrsText(c.allowedCidrs.join('\n'));
    setTagsText(c.tags.join(', '));
  }, []);

  const loadAll = useCallback(async (forceSelectId?: string | null) => {
    setLoading(true);
    try {
      const [list, cfg, dnsZones] = await Promise.all([
        api.getDnsClients(),
        api.getDnsClientSettings(),
        api.getDnsZones(),
      ]);
      setClients(list);
      setBaseDomainsText(cfg.baseDomains.join(', '));
      setZones(dnsZones);

      if (forceSelectId !== undefined) {
        setSelectedId(forceSelectId);
      } else {
        setSelectedId((prev) => (prev && list.some((c) => c.id === prev) ? prev : null));
      }
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to load clients.',
      });
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void loadAll(null);
  }, [loadAll]);

  useEffect(() => {
    if (selectedClient) {
      syncFormFromClient(selectedClient);
    }
  }, [selectedClient?.id, selectedClient, syncFormFromClient]);

  const handleCopy = async (key: string, value: string) => {
    try {
      await navigator.clipboard.writeText(value);
      setCopiedKey(key);
      window.setTimeout(() => setCopiedKey((prev) => (prev === key ? null : prev)), 1500);
    } catch {
      // Ignore clipboard failures on non-HTTPS origins
    }
  };

  const handleSaveBaseDomains = async (e: React.FormEvent) => {
    e.preventDefault();
    setFeedback(null);
    try {
      const next = splitLines(baseDomainsText);
      const updated = await api.updateDnsClientSettings(next);
      setBaseDomainsText(updated.baseDomains.join(', '));
      setFeedback({ ok: true, text: 'Base DNS domains saved.' });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save base domains.',
      });
    }
  };

  const handleCreate = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!newName.trim()) return;
    setSaving(true);
    setFeedback(null);
    try {
      let initialTokens = splitLines(newToken);
      if (initialTokens.length === 0) {
        const generated = await api.generateClientToken();
        initialTokens = [generated.token];
      }
      const created = await api.createDnsClient({
        name: newName.trim(),
        description: '',
        enabled: true,
        allowSniProxyAccess: true,
        tokens: initialTokens,
        domains: [],
        allowedCidrs: [],
        tags: [],
      });
      setNewName('');
      setNewToken('');
      await loadAll(created.id);
      syncFormFromClient(created);
      setMobileListOpen(false);
      await onClientsChanged?.();
      setFeedback({ ok: true, text: `Client '${created.name}' created.` });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to create client.',
      });
    } finally {
      setSaving(false);
    }
  };

  const handleSave = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!selectedClient || !name.trim()) return;
    setSaving(true);
    setFeedback(null);
    try {
      const updated = await api.updateDnsClient(selectedClient.id, {
        name: name.trim(),
        description: description.trim(),
        enabled,
        allowSniProxyAccess,
        tokens: splitLines(tokensText),
        domains: splitLines(domainsText),
        allowedCidrs: splitLines(cidrsText),
        tags: splitLines(tagsText),
      });
      await loadAll(updated.id);
      syncFormFromClient(updated);
      await onClientsChanged?.();
      setFeedback({ ok: true, text: `Client '${updated.name}' saved.` });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save client.',
      });
    } finally {
      setSaving(false);
    }
  };

  const handleDelete = async () => {
    if (!selectedClient) return;
    if (!window.confirm(`Delete client '${selectedClient.name}'?`)) return;
    setFeedback(null);
    try {
      const deletedName = selectedClient.name;
      await api.deleteDnsClient(selectedClient.id);
      await loadAll(null);
      await onClientsChanged?.();
      setFeedback({ ok: true, text: `Deleted client '${deletedName}'.` });
    } catch (err) {
      setFeedback({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete client.',
      });
    }
  };

  const handleAppendRandomToken = async () => {
    try {
      const res = await api.generateClientToken();
      setTokensText((prev) => (prev.trim() ? `${prev.trimEnd()}\n${res.token}` : res.token));
    } catch {
      // Ignore error
    }
  };

  const effectiveBaseDomains = useMemo(() => {
    const parsed = splitLines(baseDomainsText);
    if (parsed.length > 0) return parsed;
    if (zones.length > 0) return zones.map((z) => z.name);
    const host = window.location.hostname;
    if (host && host !== 'localhost' && !/^\d+\.\d+\.\d+\.\d+$/.test(host)) {
      return [host];
    }
    return ['dns.example.com'];
  }, [baseDomainsText, zones]);

  const currentTokens = useMemo(() => splitLines(tokensText), [tokensText]);
  const currentDomains = useMemo(() => splitLines(domainsText), [domainsText]);

  const endpointPreviews = useMemo(() => {
    const items: { label: string; kind: string; value: string }[] = [];
    const primaryBase = effectiveBaseDomains[0];

    for (const token of currentTokens) {
      items.push({
        label: `DoH (path: ${token})`,
        kind: 'DoH',
        value: `https://${primaryBase}/${token}/dns-query`,
      });
      items.push({
        label: `DoT / DoQ (subdomain: ${token})`,
        kind: 'DoT',
        value: `${token}.${primaryBase}`,
      });
      items.push({
        label: `DoQ URL (${token})`,
        kind: 'DoQ',
        value: `quic://${token}.${primaryBase}`,
      });
    }

    for (const domain of currentDomains) {
      items.push({
        label: `DoH (${domain})`,
        kind: 'DoH',
        value: `https://${domain}/dns-query`,
      });
      items.push({
        label: `DoT (${domain})`,
        kind: 'DoT',
        value: domain,
      });
      items.push({
        label: `DoQ (${domain})`,
        kind: 'DoQ',
        value: `quic://${domain}`,
      });
    }

    return items;
  }, [currentDomains, currentTokens, effectiveBaseDomains]);

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-hidden bg-[#1e1e1e] md:flex-row">
      {/* Mobile collapsible header */}
      <div className="flex shrink-0 items-center justify-between gap-2 border-b border-[#2b2b2b] bg-[#181818] px-3 py-2 md:hidden">
        <button
          type="button"
          onClick={() => setMobileListOpen((v) => !v)}
          className="flex min-w-0 items-center gap-1.5 text-xs font-semibold text-white"
        >
          {mobileListOpen ? (
            <ChevronDown className="h-3.5 w-3.5 shrink-0" />
          ) : (
            <ChevronRight className="h-3.5 w-3.5 shrink-0" />
          )}
          <Users className="h-3.5 w-3.5 shrink-0 text-[var(--accent)]" />
          <span className="truncate">
            {selectedClient ? selectedClient.name : `Clients (${clients.length})`}
          </span>
        </button>
        <button
          type="button"
          onClick={() => void loadAll()}
          className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
          title="Refresh clients"
        >
          <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} />
        </button>
      </div>

      {/* Left sidebar: clients */}
      <aside
        className={`${
          mobileListOpen ? 'flex max-h-80 border-b' : 'hidden'
        } w-full shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] md:flex md:max-h-none md:w-72 md:border-b-0`}
      >
        <div className="flex items-center justify-between border-b border-[#2b2b2b] px-4 py-3">
          <div className="flex items-center gap-2 text-xs font-semibold text-white">
            <Users className="h-4 w-4 text-[var(--accent)]" />
            Clients ({clients.length})
          </div>
          <button
            type="button"
            onClick={() => void loadAll()}
            className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
            title="Reload clients"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} />
          </button>
        </div>

        <form onSubmit={handleCreate} className="space-y-2 border-b border-[#2b2b2b] p-3">
          <input
            type="text"
            value={newName}
            onChange={(e) => setNewName(e.target.value)}
            placeholder="Client name (e.g. Mama, iPhone)"
            className="w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
          />
          <input
            type="text"
            value={newToken}
            onChange={(e) => setNewToken(e.target.value)}
            placeholder="Alias / token (optional, auto if empty)"
            className="w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-zinc-200 placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
          />
          <button
            type="submit"
            disabled={!newName.trim() || saving}
            className="flex w-full items-center justify-center gap-1.5 rounded bg-[var(--accent)] px-3 py-1.5 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-40"
          >
            <Plus className="h-3.5 w-3.5" />
            Add Client
          </button>
        </form>

        <div className="flex-1 space-y-1 overflow-y-auto p-2">
          {clients.length === 0 ? (
            <div className="p-3 text-xs text-zinc-500">
              No clients yet. Create one above to generate private DoH/DoT/DoQ endpoints and SNI Proxy access rules.
            </div>
          ) : (
            clients.map((client) => {
              const active = client.id === selectedId;
              return (
                <button
                  key={client.id}
                  type="button"
                  onClick={() => {
                    setSelectedId(client.id);
                    syncFormFromClient(client);
                    setMobileListOpen(false);
                  }}
                  className={`w-full rounded border p-2.5 text-left transition ${
                    active
                      ? 'border-[var(--accent)] bg-[#252526]'
                      : 'border-[#2b2b2b] bg-[#1e1e1e] hover:border-[#3c3c3c]'
                  } ${!client.enabled ? 'opacity-50' : ''}`}
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="truncate text-xs font-semibold text-white">
                      {client.name}
                    </span>
                    <div className="flex items-center gap-1.5">
                      {client.allowSniProxyAccess && (
                        <span title="SNI Proxy allowed">
                          <Shield className="h-3 w-3 text-[var(--accent)]" />
                        </span>
                      )}
                      <span
                        className={`h-2 w-2 rounded-full ${
                          client.enabled ? 'bg-emerald-400' : 'bg-zinc-600'
                        }`}
                      />
                    </div>
                  </div>
                  <div className="mt-1 flex items-center justify-between text-[11px] text-zinc-400">
                    <span className="truncate font-mono">
                      {client.tokens[0] ?? client.domains[0] ?? client.allowedCidrs[0] ?? 'no identifiers'}
                    </span>
                    {client.queriesCount > 0 && (
                      <span className="shrink-0 font-mono text-[10px] tabular-nums text-zinc-500">
                        {client.queriesCount}q
                      </span>
                    )}
                  </div>
                </button>
              );
            })
          )}
        </div>
      </aside>

      {/* Main editor */}
      <div className="flex min-w-0 flex-1 flex-col overflow-y-auto p-6 space-y-4">
        {/* Base DNS domains config */}
        <form
          onSubmit={handleSaveBaseDomains}
          className="rounded border border-[#2b2b2b] bg-[#181818] p-4"
        >
          <div className="flex flex-wrap items-center justify-between gap-2">
            <div>
              <div className="text-xs font-semibold text-white">Base DNS Domains (for Token / Alias URLs)</div>
              <div className="mt-0.5 text-[11px] text-zinc-400">
                Used to match <span className="font-mono text-zinc-200">&lt;token&gt;.domain</span> on DoT / DoQ / DoH and render connection strings below.
              </div>
            </div>
            <div className="flex flex-wrap items-center gap-2">
              <input
                type="text"
                value={baseDomainsText}
                onChange={(e) => setBaseDomainsText(e.target.value)}
                placeholder={zones[0]?.name ?? 'dns.example.com'}
                className="w-64 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
              />
              <button
                type="submit"
                className="inline-flex items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-1.5 text-xs text-white hover:border-[var(--accent)]"
              >
                <Save className="h-3.5 w-3.5" />
                Save Base Domains
              </button>
            </div>
          </div>
          {zones.length > 0 && (
            <div className="mt-2 flex flex-wrap items-center gap-1.5">
              <span className="text-[10px] text-zinc-500">Authoritative zones:</span>
              {zones.map((z) => (
                <button
                  key={z.id}
                  type="button"
                  onClick={() => {
                    const current = splitLines(baseDomainsText);
                    if (!current.some((x) => x.toLowerCase() === z.name.toLowerCase())) {
                      setBaseDomainsText(current.length > 0 ? `${current.join(', ')}, ${z.name}` : z.name);
                    }
                  }}
                  className="rounded border border-[#333333] bg-[#1e1e1e] px-2 py-0.5 font-mono text-[10px] text-zinc-300 hover:border-[var(--accent)] hover:text-white"
                >
                  + {z.name}
                </button>
              ))}
            </div>
          )}
        </form>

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

        {!selectedClient ? (
          <div className="rounded border border-[#2b2b2b] bg-[#181818] p-6 text-xs text-zinc-400">
            <div className="text-sm font-semibold text-white">DNS &amp; SNI Proxy Clients</div>
            <p className="mt-2">
              Select a client on the left or create a new one. Each client can bind multiple tokens/aliases, delegated custom domains, and static IP/CIDR allowlists.
            </p>
            <div className="mt-3 space-y-1 font-mono text-[11px] text-zinc-300">
              <div>• DoH path: https://&lt;domain&gt;/&lt;token-or-alias&gt;/dns-query</div>
              <div>• DoT / DoQ SNI: &lt;token-or-alias&gt;.&lt;base-domain&gt; or custom external domain</div>
              <div>• Use &ldquo;Identify Client (FusionCache)&rdquo; &amp; &ldquo;Check Client&rdquo; nodes in DNS Pipeline</div>
            </div>
          </div>
        ) : (
          <form onSubmit={handleSave} className="space-y-4">
            <section className="rounded border border-[#2b2b2b] bg-[#181818] p-4">
              <div className="flex flex-wrap items-start justify-between gap-3">
                <div className="grid min-w-0 flex-1 gap-3 sm:grid-cols-2">
                  <div>
                    <label className="block text-[11px] text-zinc-400">Client Name</label>
                    <input
                      type="text"
                      value={name}
                      onChange={(e) => setName(e.target.value)}
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs font-semibold text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Description</label>
                    <input
                      type="text"
                      value={description}
                      onChange={(e) => setDescription(e.target.value)}
                      placeholder="Optional note..."
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-zinc-200 focus:border-zinc-500 focus:outline-none"
                    />
                  </div>
                </div>

                <div className="flex flex-wrap items-center gap-2 pt-4">
                  <label className="inline-flex cursor-pointer items-center gap-2 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-zinc-200">
                    <input
                      type="checkbox"
                      checked={enabled}
                      onChange={(e) => setEnabled(e.target.checked)}
                      className="h-3.5 w-3.5 accent-[var(--accent)]"
                    />
                    <span>Active</span>
                  </label>
                  <label className="inline-flex cursor-pointer items-center gap-2 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-zinc-200">
                    <input
                      type="checkbox"
                      checked={allowSniProxyAccess}
                      onChange={(e) => setAllowSniProxyAccess(e.target.checked)}
                      className="h-3.5 w-3.5 accent-[var(--accent)]"
                    />
                    <span>Allow SNI Proxy</span>
                  </label>
                  <button
                    type="submit"
                    disabled={saving}
                    className="inline-flex items-center gap-1.5 rounded bg-[var(--accent)] px-3 py-1.5 text-xs font-semibold text-[var(--accent-fg)] hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    <Save className="h-3.5 w-3.5" />
                    {saving ? 'Saving...' : 'Save'}
                  </button>
                  <button
                    type="button"
                    onClick={() => void handleDelete()}
                    className="inline-flex items-center gap-1 rounded border border-red-800/60 bg-red-950/30 px-2.5 py-1.5 text-xs text-red-300 hover:bg-red-900/40"
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                    Delete
                  </button>
                  <button
                    type="button"
                    onClick={() => setSelectedId(null)}
                    title="Close editor"
                    className="rounded border border-[#3c3c3c] bg-[#1e1e1e] p-1.5 text-zinc-400 hover:border-white hover:text-white"
                  >
                    <X className="h-3.5 w-3.5" />
                  </button>
                </div>
              </div>

              {selectedClient.lastSeenUtc && (
                <div className="mt-3 flex flex-wrap gap-4 border-t border-[#2b2b2b] pt-2.5 font-mono text-[11px] text-zinc-400">
                  <span>Last seen: {new Date(selectedClient.lastSeenUtc).toLocaleString()}</span>
                  {selectedClient.lastSeenIp && <span>IP: {selectedClient.lastSeenIp}</span>}
                  {selectedClient.lastMatchedBy && <span>Matched by: {selectedClient.lastMatchedBy}</span>}
                  <span>Queries: {selectedClient.queriesCount}</span>
                </div>
              )}
            </section>

            {/* Identifiers grid */}
            <section className="grid gap-4 lg:grid-cols-3">
              <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2">
                <div className="flex items-center justify-between">
                  <label className="text-xs font-semibold text-white">Tokens &amp; Aliases</label>
                  <button
                    type="button"
                    onClick={() => void handleAppendRandomToken()}
                    className="inline-flex items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-0.5 text-[11px] text-zinc-200 hover:border-[var(--accent)]"
                  >
                    <KeyRound className="h-3 w-3" />
                    Random Token
                  </button>
                </div>
                <p className="text-[11px] text-zinc-400">
                  One per line. Works in DoH path (<span className="font-mono text-zinc-200">/token/dns-query</span>) and DoT/DoQ subdomain (<span className="font-mono text-zinc-200">token.domain</span>).
                </p>
                <textarea
                  rows={5}
                  value={tokensText}
                  onChange={(e) => setTokensText(e.target.value)}
                  placeholder={'mama\nx7k9p2m4q8r1'}
                  className="w-full rounded border border-[#3c3c3c] bg-[#141414] p-2 font-mono text-xs text-zinc-100 focus:border-[var(--accent)] focus:outline-none"
                />
              </div>

              <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2">
                <label className="block text-xs font-semibold text-white">Delegated / Custom Domains</label>
                <p className="text-[11px] text-zinc-400">
                  External or custom domains pointed to this server via A/AAAA/CNAME, matched against HTTP Host or TLS SNI.
                </p>
                <textarea
                  rows={5}
                  value={domainsText}
                  onChange={(e) => setDomainsText(e.target.value)}
                  placeholder={'mama.customdomain.ru\ndns.partner.org'}
                  className="w-full rounded border border-[#3c3c3c] bg-[#141414] p-2 font-mono text-xs text-zinc-100 focus:border-[var(--accent)] focus:outline-none"
                />
              </div>

              <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2">
                <label className="block text-xs font-semibold text-white">IP / CIDR Allowlist &amp; Tags</label>
                <p className="text-[11px] text-zinc-400">
                  Source IPs/subnets (matches Plain DNS, DoH, DoT, DoQ). Optional tags for Pipeline <span className="font-mono text-zinc-200">Check Client</span> node.
                </p>
                <textarea
                  rows={3}
                  value={cidrsText}
                  onChange={(e) => setCidrsText(e.target.value)}
                  placeholder={'203.0.113.5\n192.168.1.0/24'}
                  className="w-full rounded border border-[#3c3c3c] bg-[#141414] p-2 font-mono text-xs text-zinc-100 focus:border-[var(--accent)] focus:outline-none"
                />
                <input
                  type="text"
                  value={tagsText}
                  onChange={(e) => setTagsText(e.target.value)}
                  placeholder="Tags (comma-separated, e.g. family, vip)"
                  className="w-full rounded border border-[#3c3c3c] bg-[#141414] px-2.5 py-1.5 font-mono text-xs text-zinc-100 focus:border-[var(--accent)] focus:outline-none"
                />
              </div>
            </section>

            {/* Connection Endpoints Preview */}
            {endpointPreviews.length > 0 && (
              <section className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2.5">
                <div className="text-xs font-semibold text-white">Connection Strings</div>
                <div className="grid gap-2 md:grid-cols-2">
                  {endpointPreviews.map((item) => (
                    <div
                      key={`${item.kind}-${item.value}`}
                      className="flex items-center justify-between gap-2 rounded border border-[#2b2b2b] bg-[#141414] px-3 py-2"
                    >
                      <div className="min-w-0">
                        <div className="text-[10px] text-zinc-400">{item.label}</div>
                        <div className="truncate font-mono text-xs text-white" title={item.value}>
                          {item.value}
                        </div>
                      </div>
                      <button
                        type="button"
                        onClick={() => void handleCopy(`${item.kind}-${item.value}`, item.value)}
                        className="shrink-0 rounded border border-[#3c3c3c] bg-[#1e1e1e] p-1.5 text-zinc-300 hover:border-[var(--accent)] hover:text-white"
                        title="Copy"
                      >
                        {copiedKey === `${item.kind}-${item.value}` ? (
                          <Check className="h-3.5 w-3.5 text-emerald-400" />
                        ) : (
                          <Copy className="h-3.5 w-3.5" />
                        )}
                      </button>
                    </div>
                  ))}
                </div>
              </section>
            )}
          </form>
        )}
      </div>
    </div>
  );
}
