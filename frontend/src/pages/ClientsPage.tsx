import { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Check,
  ChevronDown,
  ChevronRight,
  Copy,
  ExternalLink,
  KeyRound,
  Plus,
  RefreshCw,
  Save,
  Users,
  X,
} from 'lucide-react';
import { api, type DnsClientDto, type DnsZoneDto } from '../api/client';
import { TwoStepDeleteButton } from '../components/TwoStepDeleteButton';
import { buildIpLookupUrl, extractCleanIp } from '../utils/ipLookup';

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

  const loadAll = useCallback(
    async (forceSelectId?: string | null) => {
      setLoading(true);
      try {
        const [list, dnsZones] = await Promise.all([
          api.getDnsClients(),
          api.getDnsZones(),
        ]);
        setClients(list);
        setZones(dnsZones);

        if (forceSelectId !== undefined) {
          setSelectedId(forceSelectId);
        } else {
          setSelectedId((prev) =>
            prev && list.some((c) => c.id === prev) ? prev : (list[0]?.id ?? null),
          );
        }
      } catch (err) {
        setFeedback({
          ok: false,
          text: err instanceof Error ? err.message : 'Failed to load clients.',
        });
      } finally {
        setLoading(false);
      }
    },
    [],
  );

  useEffect(() => {
    void loadAll();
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
    if (zones.length > 0) return zones.map((z) => z.name);
    const host = window.location.hostname;
    if (host && host !== 'localhost' && !/^\d+\.\d+\.\d+\.\d+$/.test(host)) {
      return [host];
    }
    return ['dns.example.com'];
  }, [zones]);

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

  const lastSeenCleanIp = selectedClient?.lastSeenIp
    ? extractCleanIp(selectedClient.lastSeenIp)
    : null;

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
            <ChevronDown className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
          ) : (
            <ChevronRight className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
          )}
          <Users className="h-3.5 w-3.5 shrink-0 text-[var(--accent)]" aria-hidden="true" />
          <span className="truncate">
            {selectedClient ? selectedClient.name : `Clients (${clients.length})`}
          </span>
        </button>
        <button
          type="button"
          onClick={() => void loadAll()}
          className="btn-icon"
          title="Refresh clients"
          aria-label="Refresh clients"
        >
          <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} aria-hidden="true" />
        </button>
      </div>

      {/* Left List */}
      <aside
        className={`${
          mobileListOpen ? 'flex max-h-80 border-b' : 'hidden'
        } w-full shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] md:flex md:max-h-none md:w-64 md:border-b-0`}
      >
        <form onSubmit={handleCreate} className="space-y-2 border-b border-[#2b2b2b] p-3">
          <div className="flex items-center justify-between">
            <span className="text-[11px] font-medium text-zinc-400">
              Clients ({clients.length})
            </span>
            <button
              type="button"
              onClick={() => void loadAll()}
              className="btn-icon hidden md:inline-flex"
              title="Reload clients"
              aria-label="Reload clients"
            >
              <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} aria-hidden="true" />
            </button>
          </div>
          <input
            type="text"
            value={newName}
            onChange={(e) => setNewName(e.target.value)}
            placeholder="Client name (e.g. Mama)"
            aria-label="New client name"
            className="ui-input"
          />
          <input
            type="text"
            value={newToken}
            onChange={(e) => setNewToken(e.target.value)}
            placeholder="Token / alias (optional)"
            aria-label="Initial token or alias"
            className="ui-input font-mono"
          />
          <button
            type="submit"
            disabled={!newName.trim() || saving}
            className="btn-primary w-full"
          >
            <Plus className="h-3.5 w-3.5" aria-hidden="true" />
            Add Client
          </button>
        </form>

        <div className="flex-1 space-y-1 overflow-y-auto p-2">
          {loading && clients.length === 0 ? (
            <div className="p-3 text-xs text-zinc-400">Loading clients...</div>
          ) : clients.length === 0 ? (
            <div className="p-3 text-xs text-zinc-400">
              No clients configured yet. Create one above to bind private DoH/DoT/DoQ endpoints and SNI access.
            </div>
          ) : (
            clients.map((client) => {
              const active = client.id === selectedId;
              const identifier =
                client.tokens[0] ?? client.domains[0] ?? client.allowedCidrs[0] ?? 'no identifiers';
              const subtitle = client.allowSniProxyAccess
                ? `${identifier} · SNI Proxy`
                : identifier;
              return (
                <button
                  key={client.id}
                  type="button"
                  onClick={() => {
                    setSelectedId(client.id);
                    syncFormFromClient(client);
                    setMobileListOpen(false);
                  }}
                  className={`w-full rounded border px-3 py-2 text-left transition ${
                    active
                      ? 'border-[var(--accent)] bg-[#232629]'
                      : 'border-transparent bg-[#1e1e1e] hover:border-[#3c3c3c]'
                  } ${!client.enabled ? 'opacity-60' : ''}`}
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="truncate text-xs font-semibold text-white">
                      {client.name}
                    </span>
                    <span className="shrink-0 font-mono text-[10px] tabular-nums text-zinc-400">
                      {client.queriesCount.toLocaleString()}q
                    </span>
                  </div>
                  <div className="mt-0.5 flex items-center justify-between gap-2">
                    <span className="truncate font-mono text-[11px] text-zinc-400">
                      {subtitle}
                    </span>
                    {!client.enabled && (
                      <span className="shrink-0 text-[10px] text-zinc-400">Off</span>
                    )}
                  </div>
                </button>
              );
            })
          )}
        </div>
      </aside>

      {/* Main Editor */}
      <main className="min-w-0 flex-1 space-y-5 overflow-y-auto p-4 sm:p-6">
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
          <div className="ui-card p-6 text-xs text-zinc-400">
            <h2 className="text-sm font-semibold text-white">DNS &amp; SNI Proxy Clients</h2>
            <p className="mt-2">
              Select a client on the left or create a new one. Each client can bind multiple tokens/aliases, delegated custom domains, and IP/CIDR allowlists.
            </p>
            <div className="mt-3 space-y-1 font-mono text-[11px] text-zinc-300">
              <div>• DoH path: https://&lt;domain&gt;/&lt;token-or-alias&gt;/dns-query</div>
              <div>• DoT / DoQ SNI: &lt;token-or-alias&gt;.&lt;base-domain&gt; or custom external domain</div>
              <div>• Pipeline nodes: Identify Client (FusionCache) &amp; Check Client</div>
            </div>
          </div>
        ) : (
          <form onSubmit={handleSave} className="space-y-5">
            <section className="ui-card-elevated p-4">
              <div className="flex flex-wrap items-start justify-between gap-3">
                <div className="grid min-w-0 flex-1 gap-3 sm:grid-cols-2">
                  <div>
                    <label htmlFor="client-name" className="block text-[11px] text-zinc-400">
                      Client Name
                    </label>
                    <input
                      id="client-name"
                      type="text"
                      value={name}
                      onChange={(e) => setName(e.target.value)}
                      className="ui-input mt-1 font-semibold"
                    />
                  </div>
                  <div>
                    <label htmlFor="client-desc" className="block text-[11px] text-zinc-400">
                      Description
                    </label>
                    <input
                      id="client-desc"
                      type="text"
                      value={description}
                      onChange={(e) => setDescription(e.target.value)}
                      placeholder="Optional note..."
                      className="ui-input mt-1 text-zinc-200"
                    />
                  </div>
                </div>

                <div className="flex flex-wrap items-center gap-2 pt-2 sm:pt-4">
                  <label className="inline-flex items-center gap-2 rounded border border-[#3c3c3c] bg-[#181818] px-2.5 py-1.5 text-xs text-zinc-200">
                    <input
                      type="checkbox"
                      checked={enabled}
                      onChange={(e) => setEnabled(e.target.checked)}
                      className="h-3.5 w-3.5 accent-[var(--accent)]"
                    />
                    <span>Enabled</span>
                  </label>
                  <label className="inline-flex items-center gap-2 rounded border border-[#3c3c3c] bg-[#181818] px-2.5 py-1.5 text-xs text-zinc-200">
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
                    disabled={saving || !name.trim()}
                    className="btn-primary"
                  >
                    <Save className="h-3.5 w-3.5" aria-hidden="true" />
                    {saving ? 'Saving...' : 'Save'}
                  </button>
                  <TwoStepDeleteButton
                    onConfirm={handleDelete}
                    ariaLabel={`Delete client ${selectedClient.name}`}
                  />
                  <button
                    type="button"
                    onClick={() => setSelectedId(null)}
                    title="Close editor"
                    aria-label="Close editor"
                    className="btn-icon border border-[#3c3c3c] bg-[#1e1e1e]"
                  >
                    <X className="h-3.5 w-3.5" aria-hidden="true" />
                  </button>
                </div>
              </div>

              <div className="mt-3 flex flex-wrap items-center gap-4 border-t border-[#2b2b2b] pt-2.5 font-mono text-[11px] text-zinc-400">
                <span>
                  Last seen:{' '}
                  {selectedClient.lastSeenUtc
                    ? new Date(selectedClient.lastSeenUtc).toLocaleString()
                    : 'Never'}
                </span>
                {selectedClient.lastSeenIp && (
                  <span className="inline-flex items-center gap-1.5">
                    IP: {selectedClient.lastSeenIp}
                    {lastSeenCleanIp && (
                      <a
                        href={buildIpLookupUrl(lastSeenCleanIp)}
                        target="_blank"
                        rel="noopener noreferrer"
                        title={`Inspect ${lastSeenCleanIp} on Censys`}
                        className="inline-flex items-center gap-0.5 text-[var(--accent)] hover:underline"
                      >
                        Censys
                        <ExternalLink className="h-2.5 w-2.5" aria-hidden="true" />
                      </a>
                    )}
                  </span>
                )}
                {selectedClient.lastMatchedBy && (
                  <span>Matched by: {selectedClient.lastMatchedBy}</span>
                )}
                <span>Queries: {selectedClient.queriesCount.toLocaleString()}</span>
              </div>
            </section>

            {/* Stacked Identifier Cards */}
            <section className="space-y-3">
              <div className="ui-card space-y-2 p-4">
                <div className="flex items-center justify-between gap-2">
                  <div>
                    <label htmlFor="client-tokens" className="text-xs font-semibold text-white">
                      Tokens &amp; Aliases
                    </label>
                    <p className="text-[11px] text-zinc-400">
                      One per line, used in DoH path (/token/dns-query) and DoT/DoQ subdomain (token.domain).
                    </p>
                  </div>
                  <button
                    type="button"
                    onClick={() => void handleAppendRandomToken()}
                    className="btn-secondary shrink-0 whitespace-nowrap py-1 text-[11px]"
                  >
                    <KeyRound className="h-3 w-3" aria-hidden="true" />
                    Random Token
                  </button>
                </div>
                <textarea
                  id="client-tokens"
                  rows={3}
                  value={tokensText}
                  onChange={(e) => setTokensText(e.target.value)}
                  placeholder={'mama\nx7k9p2m4q8r1'}
                  className="ui-input bg-[#141414] p-2.5 font-mono"
                />
              </div>

              <div className="ui-card space-y-2 p-4">
                <div>
                  <label htmlFor="client-domains" className="block text-xs font-semibold text-white">
                    Delegated Domains
                  </label>
                  <p className="text-[11px] text-zinc-400">
                    Custom domains pointed to this server, matched against HTTP Host or TLS SNI.
                  </p>
                </div>
                <textarea
                  id="client-domains"
                  rows={2}
                  value={domainsText}
                  onChange={(e) => setDomainsText(e.target.value)}
                  placeholder={'mama.dns.example.com\ndns.partner.org'}
                  className="ui-input bg-[#141414] p-2.5 font-mono"
                />
              </div>

              <div className="ui-card space-y-2.5 p-4">
                <div>
                  <div className="text-xs font-semibold text-white">
                    IP / CIDR Allowlist &amp; Tags
                  </div>
                  <p className="text-[11px] text-zinc-400">
                    Source IPs/subnets for Plain DNS, DoH, DoT, DoQ, plus optional pipeline tags for Check Client node.
                  </p>
                </div>
                <div className="grid gap-3 sm:grid-cols-2">
                  <textarea
                    aria-label="Allowed IP and CIDR list"
                    rows={2}
                    value={cidrsText}
                    onChange={(e) => setCidrsText(e.target.value)}
                    placeholder={'203.0.113.5\n192.168.1.0/24'}
                    className="ui-input bg-[#141414] p-2.5 font-mono"
                  />
                  <input
                    aria-label="Client tags"
                    type="text"
                    value={tagsText}
                    onChange={(e) => setTagsText(e.target.value)}
                    placeholder="Tags (comma-separated, e.g. family, vip)"
                    className="ui-input h-10 font-mono"
                  />
                </div>
              </div>
            </section>

            {/* Connection Strings */}
            {endpointPreviews.length > 0 && (
              <section className="ui-card-elevated space-y-2.5 p-4">
                <div className="text-xs font-semibold text-white">Connection Strings</div>
                <div className="grid gap-2 md:grid-cols-2">
                  {endpointPreviews.map((item) => {
                    const key = `${item.kind}-${item.value}`;
                    const copied = copiedKey === key;
                    return (
                      <div
                        key={key}
                        className="flex items-center justify-between gap-2 rounded border border-[#2b2b2b] bg-[#181818] px-3 py-2"
                      >
                        <div className="min-w-0">
                          <div className="text-[10px] text-zinc-400">{item.label}</div>
                          <div className="truncate font-mono text-xs text-white" title={item.value}>
                            {item.value}
                          </div>
                        </div>
                        <button
                          type="button"
                          onClick={() => void handleCopy(key, item.value)}
                          className="btn-secondary shrink-0 px-2 py-1 text-[11px]"
                        >
                          {copied ? (
                            <>
                              <Check className="h-3 w-3 text-emerald-400" aria-hidden="true" />
                              Copied
                            </>
                          ) : (
                            <>
                              <Copy className="h-3 w-3" aria-hidden="true" />
                              Copy
                            </>
                          )}
                        </button>
                      </div>
                    );
                  })}
                </div>
              </section>
            )}
          </form>
        )}
      </main>
    </div>
  );
}
