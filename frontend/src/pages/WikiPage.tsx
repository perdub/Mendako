import { useEffect, useMemo, useState } from 'react';
import {
  ArrowLeftRight,
  BookOpen,
  Boxes,
  Check,
  Code2,
  Copy,
  Globe,
  ListFilter,
  Network,
  Search,
  Shield,
  ShieldCheck,
  Users,
  Workflow,
} from 'lucide-react';
import {
  api,
  type DnsClientDto,
  type DnsZoneDto,
  type DomainListDto,
  type IngressSettingsDto,
  type ServiceStatus,
} from '../api/client';
import { ReadOnlyGraphPreview } from '../components/wiki/ReadOnlyGraphPreview';
import {
  NODE_CATALOG,
  buildClientsZonesPipeline,
  buildCustomScriptPipeline,
  buildFilteringPipeline,
  buildOverviewPipeline,
  buildSniProxyPipeline,
  type NodeDocEntry,
  type WikiEnvContext,
} from '../components/wiki/wikiData';

type ChapterId =
  | 'overview'
  | 'nodes'
  | 'zones'
  | 'lists'
  | 'clients'
  | 'sni'
  | 'tunnels'
  | 'certificates'
  | 'scripts';

const CHAPTERS: { id: ChapterId; title: string; subtitle: string; icon: typeof BookOpen }[] = [
  { id: 'overview', title: '1. Overview & Pipeline', subtitle: 'How DNS Pipeline drives everything', icon: Workflow },
  { id: 'nodes', title: '2. All DNS Nodes (17)', subtitle: 'Complete properties & ports reference', icon: Boxes },
  { id: 'zones', title: '3. Authoritative Zones', subtitle: 'Zones, SOA, records & InterfaceA', icon: Globe },
  { id: 'lists', title: '4. Domain Lists & Filtering', subtitle: 'Virtual lists, @list, Split & Merge', icon: ListFilter },
  { id: 'clients', title: '5. Clients & Access', subtitle: 'DoH tokens, DoT/DoQ aliases & ACLs', icon: Users },
  { id: 'sni', title: '6. SNI Proxy & HTTPS RR', subtitle: 'mendako_ingress, Type 65, IPv4/v6 auth', icon: Shield },
  { id: 'tunnels', title: '7. L4 TCP/UDP Tunnels', subtitle: 'Port forwarding & NIC binding', icon: ArrowLeftRight },
  { id: 'certificates', title: '8. Certificates & ACME', subtitle: 'HTTP-01, DNS-01, SAN & wildcards', icon: ShieldCheck },
  { id: 'scripts', title: '9. Custom C# Scripts', subtitle: 'Roslyn IDE, GetHttpClient() & examples', icon: Code2 },
];

const NODE_CATEGORIES: ('All' | NodeDocEntry['category'])[] = [
  'All',
  'Core',
  'Clients',
  'Security',
  'Filtering',
  'Routing',
  'Responses',
  'Resolvers',
];

function CodeBlock({ title, language, code }: { title: string; language: string; code: string }) {
  const [copied, setCopied] = useState(false);

  const handleCopy = async () => {
    try {
      await navigator.clipboard.writeText(code);
      setCopied(true);
      window.setTimeout(() => setCopied(false), 1600);
    } catch {
      // Ignore clipboard failure
    }
  };

  return (
    <div className="overflow-hidden rounded border border-[#2f2f2f] bg-[#141414]">
      <div className="flex items-center justify-between border-b border-[#262626] bg-[#1b1b1b] px-3 py-1.5 text-[11px]">
        <span className="font-medium text-zinc-300">{title}</span>
        <div className="flex items-center gap-2">
          <span className="rounded bg-[#252525] px-1.5 py-0.5 font-mono text-[10px] text-zinc-400">
            {language}
          </span>
          <button
            type="button"
            onClick={() => void handleCopy()}
            className="inline-flex items-center gap-1 rounded border border-[#3a3a3a] bg-[#202020] px-2 py-0.5 text-[11px] text-zinc-300 transition hover:border-[var(--accent)] hover:text-white"
          >
            {copied ? (
              <>
                <Check className="h-3 w-3 text-emerald-400" />
                <span>Copied</span>
              </>
            ) : (
              <>
                <Copy className="h-3 w-3" />
                <span>Copy</span>
              </>
            )}
          </button>
        </div>
      </div>
      <pre className="overflow-x-auto p-3 font-mono text-xs leading-relaxed text-zinc-200">
        <code>{code}</code>
      </pre>
    </div>
  );
}

interface WikiPageProps {
  serviceStatus: ServiceStatus | null;
}

export function WikiPage({ serviceStatus }: WikiPageProps) {
  const [activeChapter, setActiveChapter] = useState<ChapterId>('overview');
  const [nodeFilter, setNodeFilter] = useState<'All' | NodeDocEntry['category']>('All');
  const [nodeSearch, setNodeSearch] = useState('');

  const [zones, setZones] = useState<DnsZoneDto[]>([]);
  const [lists, setLists] = useState<DomainListDto[]>([]);
  const [clients, setClients] = useState<DnsClientDto[]>([]);
  const [ingressSettings, setIngressSettings] = useState<IngressSettingsDto | null>(null);

  const [selectedIpv4, setSelectedIpv4] = useState<string>('');
  const [selectedIpv6, setSelectedIpv6] = useState<string>('');
  const [selectedDomain, setSelectedDomain] = useState<string>('');

  useEffect(() => {
    let cancelled = false;
    void (async () => {
      const [z, l, c, ing] = await Promise.allSettled([
        api.getDnsZones(),
        api.getDomainLists(),
        api.getDnsClients(),
        api.getIngressSettings(),
      ]);
      if (cancelled) return;
      if (z.status === 'fulfilled') setZones(z.value);
      if (l.status === 'fulfilled') setLists(l.value);
      if (c.status === 'fulfilled') setClients(c.value);
      if (ing.status === 'fulfilled') setIngressSettings(ing.value);
    })();
    return () => {
      cancelled = true;
    };
  }, []);

  const interfaceOptions = useMemo(() => {
    const ifaces = serviceStatus?.interfaces ?? [];
    const ipv4s: { address: string; iface: string; scope: string }[] = [];
    const ipv6s: { address: string; iface: string; scope: string }[] = [];

    for (const nic of ifaces) {
      for (const addr of nic.addresses ?? []) {
        if (addr.scope === 'loopback') continue;
        if (addr.family === 'IPv4') {
          ipv4s.push({ address: addr.address, iface: nic.name, scope: addr.scope });
        } else if (addr.family === 'IPv6') {
          ipv6s.push({ address: addr.address, iface: nic.name, scope: addr.scope });
        }
      }
    }
    ipv4s.sort((a, b) => (a.scope === 'public' ? -1 : b.scope === 'public' ? 1 : 0));
    ipv6s.sort((a, b) => (a.scope === 'public' ? -1 : b.scope === 'public' ? 1 : 0));
    return { ipv4s, ipv6s };
  }, [serviceStatus]);

  const effectiveEnv: WikiEnvContext = useMemo(() => {
    const ipv4Item =
      interfaceOptions.ipv4s.find((x) => x.address === selectedIpv4) ??
      interfaceOptions.ipv4s[0];
    const ipv6Item =
      interfaceOptions.ipv6s.find((x) => x.address === selectedIpv6) ??
      interfaceOptions.ipv6s[0];

    const ipv4 = ipv4Item?.address ?? '203.0.113.10';
    const ipv6 = ipv6Item?.address ?? '2001:db8:1::10';
    const interfaceName = ipv4Item?.iface ?? ipv6Item?.iface ?? serviceStatus?.interfaces?.[0]?.name ?? 'eth0';
    const domain =
      (selectedDomain && selectedDomain.trim()) ||
      zones[0]?.name ||
      'dns.yourdomain.tld';

    const v4Parts = ipv4.split('.');
    const defaultV4Subnet = v4Parts.length === 4 ? `${v4Parts[0]}.${v4Parts[1]}.${v4Parts[2]}.0/24` : '203.0.113.0/24';
    const v6Parts = ipv6.split(':').filter(Boolean);
    const defaultV6Prefix = v6Parts.length >= 3 ? `${v6Parts.slice(0, 4).join(':')}:8000::/67` : '2001:db8:1:8000::/67';

    const firstClient = clients[0];
    return {
      ipv4,
      ipv6,
      ipv4Subnet: ingressSettings?.ipv4Subnet || defaultV4Subnet,
      ipv6Prefix: ingressSettings?.ipv6HmacPrefix || defaultV6Prefix,
      interfaceName,
      domain,
      clientName: firstClient?.name || 'laptop',
      clientAlias: firstClient?.domains?.[0] || `${firstClient?.tokens?.[0] || 'laptop'}.${domain}`,
      clientToken: firstClient?.tokens?.[0] || 'laptop-token',
      listName: lists[0]?.name || 'AdsAndProxy',
    };
  }, [interfaceOptions, selectedIpv4, selectedIpv6, selectedDomain, serviceStatus, zones, clients, lists, ingressSettings]);

  const filteredNodes = useMemo(() => {
    const q = nodeSearch.trim().toLowerCase();
    return NODE_CATALOG.filter((n) => {
      if (nodeFilter !== 'All' && n.category !== nodeFilter) return false;
      if (!q) return true;
      return (
        n.displayName.toLowerCase().includes(q) ||
        n.fullName.toLowerCase().includes(q) ||
        n.summary.toLowerCase().includes(q)
      );
    });
  }, [nodeFilter, nodeSearch]);

  return (
    <div className="flex min-h-0 flex-1 overflow-hidden bg-[#1e1e1e] text-[#cccccc]">
      {/* Left chapter sidebar */}
      <aside className="hidden w-72 shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] p-3 md:flex">
        <div className="mb-3 flex items-center gap-2 border-b border-[#2b2b2b] pb-3">
          <BookOpen className="h-4 w-4 text-[var(--accent)]" />
          <div>
            <h2 className="text-xs font-semibold uppercase tracking-wider text-white">
              Mendako Wiki
            </h2>
            <p className="text-[11px] text-zinc-500">
              Architecture, nodes &amp; live examples
            </p>
          </div>
        </div>

        <nav className="flex-1 space-y-1 overflow-y-auto pr-1">
          {CHAPTERS.map((ch) => {
            const Icon = ch.icon;
            const active = activeChapter === ch.id;
            return (
              <button
                key={ch.id}
                type="button"
                onClick={() => setActiveChapter(ch.id)}
                className={`flex w-full items-start gap-2.5 rounded border px-2.5 py-2 text-left transition ${
                  active
                    ? 'border-[var(--accent)] bg-[#23272b] text-white'
                    : 'border-transparent text-zinc-400 hover:bg-[#222222] hover:text-zinc-200'
                }`}
              >
                <Icon
                  className={`mt-0.5 h-4 w-4 shrink-0 ${
                    active ? 'text-[var(--accent)]' : 'text-zinc-500'
                  }`}
                />
                <div className="min-w-0">
                  <div className="text-xs font-medium">{ch.title}</div>
                  <div className="truncate text-[11px] text-zinc-500">{ch.subtitle}</div>
                </div>
              </button>
            );
          })}
        </nav>
      </aside>

      {/* Main area */}
      <div className="flex min-w-0 flex-1 flex-col overflow-hidden">
        {/* Live host interface & domain substitution bar */}
        <div className="flex flex-wrap items-center gap-3 border-b border-[#2b2b2b] bg-[#161616] px-5 py-2.5 text-xs">
          <div className="flex items-center gap-1.5 text-[11px] font-medium text-zinc-400">
            <Network className="h-3.5 w-3.5 text-[var(--accent)]" />
            <span>Live Examples Context:</span>
          </div>

          <label className="flex items-center gap-1.5">
            <span className="text-[11px] text-zinc-500">IPv4</span>
            <select
              value={effectiveEnv.ipv4}
              onChange={(e) => setSelectedIpv4(e.target.value)}
              className="rounded border border-[#333] bg-[#1e1e1e] px-2 py-1 font-mono text-[11px] text-white focus:border-[var(--accent)] focus:outline-none"
            >
              {interfaceOptions.ipv4s.length > 0 ? (
                interfaceOptions.ipv4s.map((x) => (
                  <option key={`${x.iface}-${x.address}`} value={x.address}>
                    {x.address} ({x.iface} · {x.scope})
                  </option>
                ))
              ) : (
                <option value="203.0.113.10">203.0.113.10 (example public)</option>
              )}
            </select>
          </label>

          <label className="flex items-center gap-1.5">
            <span className="text-[11px] text-zinc-500">IPv6</span>
            <select
              value={effectiveEnv.ipv6}
              onChange={(e) => setSelectedIpv6(e.target.value)}
              className="rounded border border-[#333] bg-[#1e1e1e] px-2 py-1 font-mono text-[11px] text-white focus:border-[var(--accent)] focus:outline-none"
            >
              {interfaceOptions.ipv6s.length > 0 ? (
                interfaceOptions.ipv6s.map((x) => (
                  <option key={`${x.iface}-${x.address}`} value={x.address}>
                    {x.address} ({x.iface} · {x.scope})
                  </option>
                ))
              ) : (
                <option value="2001:db8:1::10">2001:db8:1::10 (example IPv6)</option>
              )}
            </select>
          </label>

          <label className="flex items-center gap-1.5">
            <span className="text-[11px] text-zinc-500">Zone / Domain</span>
            {zones.length > 0 ? (
              <select
                value={effectiveEnv.domain}
                onChange={(e) => setSelectedDomain(e.target.value)}
                className="rounded border border-[#333] bg-[#1e1e1e] px-2 py-1 font-mono text-[11px] text-white focus:border-[var(--accent)] focus:outline-none"
              >
                {zones.map((z) => (
                  <option key={z.id} value={z.name}>
                    {z.name}
                  </option>
                ))}
              </select>
            ) : (
              <input
                type="text"
                value={effectiveEnv.domain}
                onChange={(e) => setSelectedDomain(e.target.value)}
                placeholder="dns.yourdomain.tld"
                className="w-40 rounded border border-[#333] bg-[#1e1e1e] px-2 py-1 font-mono text-[11px] text-white focus:border-[var(--accent)] focus:outline-none"
              />
            )}
          </label>
        </div>

        <main className="min-h-0 flex-1 overflow-y-auto p-5 md:p-7">
          <div className="mx-auto max-w-5xl space-y-6">
            {/* Mobile chapter pills */}
            <div className="flex flex-wrap gap-1.5 md:hidden">
              {CHAPTERS.map((ch) => (
                <button
                  key={ch.id}
                  type="button"
                  onClick={() => setActiveChapter(ch.id)}
                  className={`rounded border px-2.5 py-1 text-xs font-medium ${
                    activeChapter === ch.id
                      ? 'border-[var(--accent)] bg-[var(--accent)] text-[var(--accent-fg)]'
                      : 'border-[#333] bg-[#181818] text-zinc-300'
                  }`}
                >
                  {ch.title}
                </button>
              ))}
            </div>

            {activeChapter === 'overview' && (
              <section className="space-y-5">
                <header className="border-b border-[#2b2b2b] pb-3">
                  <h1 className="text-lg font-semibold text-white">
                    1. Getting Started &amp; How Mendako Works
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Step-by-step mental model: everything starts in the DNS Pipeline graph, then connects Zones, Lists, Clients, SNI Proxy, and Tunnels.
                  </p>
                </header>

                <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
                  <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2">
                    <h3 className="font-semibold text-white">Core Principle: DNS Pipeline First</h3>
                    <p className="text-zinc-400">
                      Unlike static config-based DNS servers, Mendako executes every incoming DNS query through the directed node graph you design on the{' '}
                      <span className="text-white">DNS Pipeline</span> page.
                    </p>
                    <ul className="list-disc space-y-1 pl-4 text-zinc-400">
                      <li><strong className="text-zinc-200">DNS Entry</strong> receives UDP/TCP (<code className="text-zinc-200">:53</code>), DoT/DoQ (<code className="text-zinc-200">:853</code>), and DoH (<code className="text-zinc-200">/dns-query</code>).</li>
                      <li><strong className="text-zinc-200">Router nodes</strong> (<code className="text-zinc-200">Domain List Match</code>, <code className="text-zinc-200">Check Client</code>, <code className="text-zinc-200">Route by Regex</code>) only branch — they do not block or mutate answers on their own.</li>
                      <li><strong className="text-zinc-200">Terminating nodes</strong> (<code className="text-zinc-200">Block / Static Response</code>, resolvers) write <code className="text-zinc-200">DnsContext.Response</code> and stop the chain unless <code className="text-zinc-200">ContinueToNext</code> is enabled.</li>
                    </ul>
                  </div>

                  <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2">
                    <h3 className="font-semibold text-white">Step-by-Step Setup Sequence</h3>
                    <ol className="list-decimal space-y-1.5 pl-4 text-zinc-400">
                      <li>Issue or import a TLS certificate in <span className="text-white">Certificates</span> for <code className="text-zinc-200">{effectiveEnv.domain}</code>.</li>
                      <li>Verify enabled DNS listeners in <span className="text-white">Settings → DNS</span> and open ports <code className="text-zinc-200">53</code>, <code className="text-zinc-200">80</code>, <code className="text-zinc-200">443</code>, <code className="text-zinc-200">853</code> in firewall.</li>
                      <li>Optionally create <span className="text-white">DNS Zones</span>, <span className="text-white">Domain Lists</span>, and <span className="text-white">Clients</span>.</li>
                      <li>Wire them inside <span className="text-white">DNS Pipeline</span> and click <span className="text-white">Save &amp; Apply</span> (versioned with instant rollback).</li>
                      <li>Optionally configure L4/TLS routing in <span className="text-white">SNI Proxy</span> and <span className="text-white">Tunnels</span>.</li>
                    </ol>
                  </div>
                </div>

                <ReadOnlyGraphPreview
                  title="Standard Production DNS Pipeline (Click any node to inspect)"
                  subtitle={`Uses your selected zone "${effectiveEnv.domain}" and DoT upstreams`}
                  nodes={buildOverviewPipeline(effectiveEnv)}
                />

                <CodeBlock
                  title={`Verify your resolver endpoints against ${effectiveEnv.ipv4} / ${effectiveEnv.domain}`}
                  language="bash"
                  code={`# Plain UDP / TCP DNS against interface ${effectiveEnv.interfaceName} (${effectiveEnv.ipv4}):
dig @${effectiveEnv.ipv4} ExAmPlE.CoM A

# DNS-over-TLS (DoT :853/tcp):
kdig -d @${effectiveEnv.ipv4} +tls-ca +tls-host=${effectiveEnv.domain} cloudflare.com A

# DNS-over-QUIC (DoQ :853/udp):
kdig @${effectiveEnv.ipv4} +quic +tls-host=${effectiveEnv.domain} cloudflare.com A

# DNS-over-HTTPS (DoH :443):
curl -sS -H 'accept: application/dns-json' "https://${effectiveEnv.domain}/dns-query?name=cloudflare.com&type=A"`}
                />
              </section>
            )}

            {activeChapter === 'nodes' && (
              <section className="space-y-4">
                <header className="border-b border-[#2b2b2b] pb-3">
                  <h1 className="text-lg font-semibold text-white">
                    2. Complete Built-In DNS Nodes Reference ({NODE_CATALOG.length} Nodes)
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Every default node from <code className="text-zinc-200">Mendako.Scripts.Default.Dns</code>, its configuration properties, and its outgoing ports.
                  </p>
                </header>

                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div className="flex flex-wrap gap-1">
                    {NODE_CATEGORIES.map((cat) => (
                      <button
                        key={cat}
                        type="button"
                        onClick={() => setNodeFilter(cat)}
                        className={`rounded border px-2.5 py-1 text-xs transition ${
                          nodeFilter === cat
                            ? 'border-[var(--accent)] bg-[var(--accent)] text-[var(--accent-fg)] font-medium'
                            : 'border-[#333] bg-[#181818] text-zinc-400 hover:text-white'
                        }`}
                      >
                        {cat}
                      </button>
                    ))}
                  </div>

                  <div className="relative">
                    <Search className="pointer-events-none absolute left-2.5 top-2 h-3.5 w-3.5 text-zinc-500" />
                    <input
                      type="text"
                      value={nodeSearch}
                      onChange={(e) => setNodeSearch(e.target.value)}
                      placeholder="Filter nodes..."
                      className="rounded border border-[#333] bg-[#181818] py-1 pl-8 pr-3 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                </div>

                <div className="space-y-3">
                  {filteredNodes.map((n) => (
                    <article key={n.fullName} className="rounded border border-[#2b2b2b] bg-[#181818] p-4">
                      <div className="flex flex-wrap items-center justify-between gap-2">
                        <div className="flex items-center gap-2">
                          <h3 className="text-sm font-semibold text-white">{n.displayName}</h3>
                          <span className="rounded border border-[#333] bg-[#222] px-2 py-0.5 text-[10px] text-zinc-300">
                            {n.category}
                          </span>
                        </div>
                        <code className="font-mono text-[11px] text-zinc-500">{n.fullName}</code>
                      </div>

                      <p className="mt-1.5 text-xs text-zinc-300">{n.summary}</p>

                      <div className="mt-2.5 flex flex-wrap items-center gap-1.5 text-[11px]">
                        <span className="text-zinc-500">Outgoing ports:</span>
                        {n.outputs.map((o) => (
                          <span key={o} className="rounded bg-[#252525] px-2 py-0.5 font-mono text-emerald-300">
                            {o}
                          </span>
                        ))}
                      </div>

                      {n.properties.length > 0 && (
                        <div className="mt-3 overflow-x-auto rounded border border-[#262626] bg-[#141414]">
                          <table className="w-full text-left text-[11px]">
                            <thead className="border-b border-[#262626] bg-[#1b1b1b] text-zinc-400">
                              <tr>
                                <th className="px-2.5 py-1.5 font-medium">Property</th>
                                <th className="px-2.5 py-1.5 font-medium">Default</th>
                                <th className="px-2.5 py-1.5 font-medium">Behavior</th>
                              </tr>
                            </thead>
                            <tbody className="divide-y divide-[#222]">
                              {n.properties.map((p) => (
                                <tr key={p.name}>
                                  <td className="px-2.5 py-1.5 font-medium text-zinc-200">{p.name}</td>
                                  <td className="px-2.5 py-1.5 font-mono text-amber-300">{p.defaultVal ?? '—'}</td>
                                  <td className="px-2.5 py-1.5 text-zinc-400">{p.details}</td>
                                </tr>
                              ))}
                            </tbody>
                          </table>
                        </div>
                      )}

                      <p className="mt-2.5 text-[11px] text-zinc-400">
                        <span className="font-medium text-zinc-300">Best practice:</span> {n.tip}
                      </p>
                    </article>
                  ))}
                </div>
              </section>
            )}

            {activeChapter === 'zones' && (
              <section className="space-y-5">
                <header className="border-b border-[#2b2b2b] pb-3">
                  <h1 className="text-lg font-semibold text-white">
                    3. Authoritative DNS Zones
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Host your own domain zones (A, AAAA, TXT, CNAME, MX, SRV, CAA, dynamic InterfaceA/AAAA, and automated ACME DNS-01).
                  </p>
                </header>

                <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                  <h3 className="font-semibold text-white">Step 1. Registrar / Parent Zone Delegation</h3>
                  <p className="text-zinc-400">
                    To make public resolvers (<code className="text-zinc-200">1.1.1.1</code>, <code className="text-zinc-200">8.8.8.8</code>) query your Mendako server authoritatively for{' '}
                    <code className="text-zinc-200">{effectiveEnv.domain}</code>, create glue &amp; NS records at your parent registrar / Cloudflare DNS (set to <strong className="text-white">DNS only</strong>, proxy OFF):
                  </p>
                  <CodeBlock
                    title="Parent DNS Records (Example Delegation)"
                    language="zone"
                    code={`ns1.${effectiveEnv.domain}.   IN  A     ${effectiveEnv.ipv4}
ns1.${effectiveEnv.domain}.   IN  AAAA  ${effectiveEnv.ipv6}
${effectiveEnv.domain}.       IN  NS    ns1.${effectiveEnv.domain}.`}
                  />
                </div>

                <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                  <h3 className="font-semibold text-white">Step 2. Create the Zone &amp; Records in Mendako</h3>
                  <ol className="list-decimal space-y-1.5 pl-4 text-zinc-400">
                    <li>Open <span className="text-white">DNS Zones</span> and add zone <code className="text-zinc-200">{effectiveEnv.domain}</code> with Primary NS <code className="text-zinc-200">ns1.{effectiveEnv.domain}</code> and RNAME <code className="text-zinc-200">hostmaster.{effectiveEnv.domain}</code>.</li>
                    <li>Add records using <code className="text-zinc-200">@</code> for the apex, <code className="text-zinc-200">*</code> for wildcards, or host labels like <code className="text-zinc-200">ns1</code> / <code className="text-zinc-200">www</code>:
                      <ul className="mt-1 list-disc pl-5">
                        <li><strong className="text-zinc-200">Static:</strong> <code className="text-zinc-200">@ A {effectiveEnv.ipv4}</code>, <code className="text-zinc-200">@ AAAA {effectiveEnv.ipv6}</code>, <code className="text-zinc-200">@ TXT "v=spf1 -all"</code>.</li>
                        <li><strong className="text-zinc-200">Dynamic Interface Binding:</strong> use <code className="text-emerald-300">InterfaceA</code> or <code className="text-emerald-300">InterfaceAAAA</code> with value <code className="text-zinc-200">{effectiveEnv.interfaceName}</code> (or empty for primary NIC) — Mendako automatically responds with the live IP of that NIC.</li>
                      </ul>
                    </li>
                    <li>Ensure <strong className="text-white">Authoritative DNS (Zones)</strong> is in your <span className="text-white">DNS Pipeline</span> (placed <strong className="text-white">after</strong> <code className="text-zinc-200">Anti-Amplification</code> and <strong className="text-white">before</strong> <code className="text-zinc-200">DNS Cache</code>), with its <code className="text-zinc-200">Fallback</code> port wired to <code className="text-zinc-200">DNS Cache</code>.</li>
                  </ol>
                </div>

                <CodeBlock
                  title="Verify Authoritative Replies (aa flag + 0x20 casing preservation)"
                  language="bash"
                  code={`# Direct authoritative UDP/TCP test against your server IP:
dig @${effectiveEnv.ipv4} ${effectiveEnv.domain} A +norecurse
dig @${effectiveEnv.ipv4} dNs.${effectiveEnv.domain.toUpperCase()} TXT +norecurse

# Verify public recursive propagation through Cloudflare:
dig @1.1.1.1 ${effectiveEnv.domain} TXT`}
                />
              </section>
            )}

            {activeChapter === 'lists' && (
              <section className="space-y-5">
                <header className="border-b border-[#2b2b2b] pb-3">
                  <h1 className="text-lg font-semibold text-white">
                    4. Virtual Domain Lists &amp; Filtering
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Combine external blocklists, custom domains, exceptions, and nested list references inside one editor, then route cleanly in the pipeline.
                  </p>
                </header>

                <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                  <h3 className="font-semibold text-white">Unified Virtual List Syntax</h3>
                  <p className="text-zinc-400">
                    On the <span className="text-white">Domain Lists</span> page, a single unified text box automatically parses URLs, domains, wildcards, exceptions, nested lists, and <code className="text-zinc-200"># @section</code> bookmarks for quick right-hand jump navigation. Duplicate entries are automatically deduplicated by the compiled <code className="text-zinc-200">FlatDomainTrie</code>.
                  </p>
                  <CodeBlock
                    title={`Example Domain List "${effectiveEnv.listName}"`}
                    language="text"
                    code={`# @section External Blocklists
https://raw.githubusercontent.com/hagezi/dns-blocklists/main/wildcard/pro.mini-onlydomains.txt
https://small.oisd.nl/domainswild2

# @section Include Another Virtual List
@list:custom-corporate-ads

# @section Custom Blocked & Allowed Rules
tracking.${effectiveEnv.domain}
*.doubleclick.net

# Exceptions (whitelist overrides even if present in external URLs):
!analytics-safe.${effectiveEnv.domain}`}
                  />
                </div>

                <ReadOnlyGraphPreview
                  title="Filtering + Split & Merge Pattern (Pure Router + Verdict)"
                  subtitle="Domain List Match routes to NXDOMAIN; Split & Merge lets an Allow branch override Block"
                  nodes={buildFilteringPipeline(effectiveEnv)}
                  heightClass="h-[430px]"
                />
              </section>
            )}

            {activeChapter === 'clients' && (
              <section className="space-y-5">
                <header className="border-b border-[#2b2b2b] pb-3">
                  <h1 className="text-lg font-semibold text-white">
                    5. Clients, Encrypted Tokens &amp; Per-Client Pipelines
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Authenticate devices cleanly over DoH, DoT, DoQ, or static IPs/CIDR, and apply separate pipelines or SNI Proxy permissions per client.
                  </p>
                </header>

                <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                  <h3 className="font-semibold text-white">How Client Identification Works</h3>
                  <ul className="list-disc space-y-1.5 pl-4 text-zinc-400">
                    <li><strong className="text-zinc-200">DoH Token Path:</strong> client <code className="text-zinc-200">{effectiveEnv.clientName}</code> queries <code className="text-emerald-300">https://{effectiveEnv.domain}/{effectiveEnv.clientToken}/dns-query</code>.</li>
                    <li><strong className="text-zinc-200">DoT / DoQ Subdomain Alias:</strong> set an alias like <code className="text-zinc-200">{effectiveEnv.clientAlias}</code> (with a wildcard cert <code className="text-zinc-200">*.{effectiveEnv.domain}</code> + wildcard DNS record <code className="text-zinc-200">* A {effectiveEnv.ipv4}</code>) so DoT/DoQ clients identify by TLS SNI without any path.</li>
                    <li><strong className="text-zinc-200">Custom External Domain Delegation:</strong> delegate any external domain via CNAME/NS or SNI alias to the client profile.</li>
                    <li><strong className="text-zinc-200">Cache Isolation Rule:</strong> always place <code className="text-zinc-200">Identify Client</code> and <code className="text-zinc-200">Check Client</code> <strong className="text-white">before</strong> <code className="text-zinc-200">DNS Cache</code> so unauthorized clients never read cached entries meant for authorized policies.</li>
                  </ul>
                </div>

                <ReadOnlyGraphPreview
                  title="Authenticated Client Pipeline (Identify -> Check -> Zones / Cache)"
                  subtitle="Unauthorized queries branch directly to Refused before reaching Cache or Zones"
                  nodes={buildClientsZonesPipeline(effectiveEnv)}
                />

                <CodeBlock
                  title={`Test client "${effectiveEnv.clientName}" over DoH and DoT`}
                  language="bash"
                  code={`# Authenticated DoH endpoint with token "${effectiveEnv.clientToken}":
curl -sS -H 'accept: application/dns-json' "https://${effectiveEnv.domain}/${effectiveEnv.clientToken}/dns-query?name=cloudflare.com&type=A"

# Authenticated DoT via client alias "${effectiveEnv.clientAlias}":
kdig -d @${effectiveEnv.ipv4} +tls-ca +tls-host=${effectiveEnv.clientAlias} cloudflare.com A`}
                />
              </section>
            )}

            {activeChapter === 'sni' && (
              <section className="space-y-5">
                <header className="border-b border-[#2b2b2b] pb-3">
                  <h1 className="text-lg font-semibold text-white">
                    6. SNI Proxy (`mendako_ingress`), HTTPS Records &amp; IPv4/IPv6 Auth
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    End-to-end guide: how Rust SNI/QUIC proxying, RFC 9460 HTTPS (Type 65) records, Alt-Ports, IPv4 subnets, and stateless /67 IPv6 HMAC tokens fit together.
                  </p>
                </header>

                <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                  <h3 className="font-semibold text-white">Step 1. Configure `mendako_ingress` Settings</h3>
                  <ul className="list-disc space-y-1.5 pl-4 text-zinc-400">
                    <li>Enable <span className="text-white">SNI Proxy</span> in <span className="text-white">SNI Proxy → Settings</span>: binds <code className="text-zinc-200">:80/tcp</code>, <code className="text-zinc-200">:443/tcp</code> (TLS ClientHello peek), and <code className="text-zinc-200">:443/udp</code> (QUIC v1/v2 Initial decrypt + SNI peek).</li>
                    <li><strong className="text-zinc-200">Kestrel Loopback Routing:</strong> add high-priority routes for <code className="text-zinc-200">{effectiveEnv.domain}</code> (and admin UI hostname) with target <code className="text-zinc-200">Kestrel</code> so web UI and DoH remain reachable on port 443.</li>
                    <li><strong className="text-zinc-200">Security Default:</strong> keep <code className="text-zinc-200">defaultPolicy = Drop</code> (or <code className="text-zinc-200">DynamicSni</code> with <code className="text-emerald-300">defaultDynamicRequireAuth = true</code>) so random internet scanners cannot turn your VPS into an open proxy or trigger SSRF.</li>
                    <li><strong className="text-zinc-200">Targets supported in SNI Rules:</strong> regex or <strong className="text-white">Domain List</strong> matching to <code className="text-zinc-200">Upstream</code> (Nginx + optional PROXY protocol v1/v2), <code className="text-zinc-200">SOCKS5</code> (e.g. Tor <code className="text-zinc-200">127.0.0.1:9050</code> for <code className="text-zinc-200">\.onion$</code>), or <code className="text-zinc-200">DynamicOrigin</code> (DoT-backed resolution).</li>
                  </ul>
                </div>

                <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                  <h3 className="font-semibold text-white">Step 2. How 3-Tier Authorization Works (IPv4 Subnet, IPv6 /67 HMAC &amp; Alt-Port)</h3>
                  <div className="grid grid-cols-1 gap-3 md:grid-cols-3">
                    <div className="rounded border border-[#2f2f2f] bg-[#141414] p-3">
                      <div className="font-semibold text-emerald-300">Tier 1 · Stateless IPv6 /67 HMAC</div>
                      <p className="mt-1 text-[11px] text-zinc-400">
                        Reserve a <code className="text-zinc-200">{effectiveEnv.ipv6Prefix}</code> prefix with fixed top/bottom IID bits (e.g. 8 top + 8 bottom bits fixed). DNS returns a unique HMAC-encoded IPv6 for the time bucket + SNI. Rust validates any of <code className="text-zinc-200">[t-1, t, t+1]</code> windows with zero state!
                      </p>
                    </div>
                    <div className="rounded border border-[#2f2f2f] bg-[#141414] p-3">
                      <div className="font-semibold text-sky-300">Tier 2 · IPv4 Subnet &amp; DNS Whitelist</div>
                      <p className="mt-1 text-[11px] text-zinc-400">
                        Configure <code className="text-zinc-200">IPv4 Subnet</code> (e.g. <code className="text-zinc-200">{effectiveEnv.ipv4Subnet}</code>). When an authorized DoH/DoT/DoQ client resolves a proxied domain via <code className="text-zinc-200">HTTPS / SNI Proxy Target</code>, Mendako calls <code className="text-zinc-200">edge_allow_client</code> (sliding TTL, CGNAT-aware) and returns an IP from your IPv4 pool.
                      </p>
                    </div>
                    <div className="rounded border border-[#2f2f2f] bg-[#141414] p-3">
                      <div className="font-semibold text-amber-300">Tier 3 · Alt-Port HTTPS Hints</div>
                      <p className="mt-1 text-[11px] text-zinc-400">
                        Enable <code className="text-zinc-200">alt_tls_listen</code> / <code className="text-zinc-200">alt_quic_listen</code> (e.g. <code className="text-zinc-200">:23443</code>). The DNS node emits RFC 9460 <code className="text-zinc-200">HTTPS (Type 65)</code> records with <code className="text-zinc-200">alpn=h2,h3</code>, <code className="text-zinc-200">port=23443</code>, and <code className="text-zinc-200">ipv4hint/ipv6hint</code> for Safari &amp; Chromium.
                      </p>
                    </div>
                  </div>
                </div>

                <ReadOnlyGraphPreview
                  title="Complete DNS-to-SNI-Proxy Pipeline"
                  subtitle={`Routes domains matching "${effectiveEnv.listName}" to HTTPS / SNI Proxy Target with ${effectiveEnv.ipv4Subnet} & ${effectiveEnv.ipv6Prefix}`}
                  nodes={buildSniProxyPipeline(effectiveEnv)}
                />

                <CodeBlock
                  title="Verify Type 65 HTTPS + A/AAAA synthesis for proxied domains"
                  language="bash"
                  code={`# Query your authenticated DoH endpoint for HTTPS (Type 65) + A/AAAA hints:
kdig @${effectiveEnv.ipv4} +https=/${effectiveEnv.clientToken}/dns-query +tls-host=${effectiveEnv.domain} example.com HTTPS
kdig @${effectiveEnv.ipv4} +https=/${effectiveEnv.clientToken}/dns-query +tls-host=${effectiveEnv.domain} example.com AAAA`}
                />
              </section>
            )}

            {activeChapter === 'tunnels' && (
              <section className="space-y-5">
                <header className="border-b border-[#2b2b2b] pb-3">
                  <h1 className="text-lg font-semibold text-white">
                    7. L4 TCP &amp; UDP Tunnels
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Forward arbitrary non-HTTP/non-TLS TCP or UDP ports with live per-interface IP binding and hot reconciliation.
                  </p>
                </header>

                <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                  <h3 className="font-semibold text-white">Configuring Tunnels on the Tunnels Page</h3>
                  <ul className="list-disc space-y-1.5 pl-4 text-zinc-400">
                    <li><strong className="text-zinc-200">Listen Endpoint:</strong> bind a specific NIC address (e.g. <code className="text-zinc-200">{effectiveEnv.ipv4}:9339</code>) or wildcard <code className="text-zinc-200">[::]:9339</code>.</li>
                    <li><strong className="text-zinc-200">Protocol:</strong> choose <code className="text-zinc-200">Tcp</code>, <code className="text-zinc-200">Udp</code>, or <code className="text-zinc-200">Both</code>.</li>
                    <li><strong className="text-zinc-200">Target:</strong> hostname or IP:port (e.g. <code className="text-zinc-200">game.example.com:9339</code>).</li>
                    <li><strong className="text-zinc-200">Outbound Interface / Bind IP:</strong> pick an IP from the DB-backed <code className="text-zinc-200">NetworkInterfaces</code> table (useful on multi-IP VPS or IPv6 egress like <code className="text-zinc-200">{effectiveEnv.ipv6}</code>).</li>
                    <li><strong className="text-zinc-200">PROXY Protocol:</strong> optional on TCP tunnels; disabled on raw UDP forwarding so game/VoIP packets pass unmodified.</li>
                  </ul>
                </div>

                <CodeBlock
                  title="Example Tunnel JSON Config (Equivalent to nginx stream block)"
                  language="json"
                  code={`{
  "name": "Game UDP+TCP Forward",
  "enabled": true,
  "protocol": "Both",
  "listenAddress": "${effectiveEnv.ipv4}:9339",
  "target": "game.brawlstarsgame.com:9339",
  "outboundBind": "${effectiveEnv.ipv4}",
  "idleTimeoutSecs": 18000,
  "proxyProtocol": 0,
  "tcpNoDelay": true,
  "tcpKeepAlive": true
}`}
                />
              </section>
            )}

            {activeChapter === 'certificates' && (
              <section className="space-y-5">
                <header className="border-b border-[#2b2b2b] pb-3">
                  <h1 className="text-lg font-semibold text-white">
                    8. Certificates, Admin TLS &amp; ACME Automation
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Serve separate certificates for your Web Admin IP/domain and public DNS/DoT/DoQ endpoints via SNI selection.
                  </p>
                </header>

                <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                  <h3 className="font-semibold text-white">Certificate Types &amp; Selection Order</h3>
                  <ul className="list-disc space-y-1.5 pl-4 text-zinc-400">
                    <li><strong className="text-zinc-200">Self-Signed Generation:</strong> click <span className="text-white">Generate</span> and use the quick suggestion chips populated directly from your <span className="text-white">DNS Zones</span> (<code className="text-zinc-200">{effectiveEnv.domain}</code>, <code className="text-zinc-200">*.{effectiveEnv.domain}</code>) and live host IPs (<code className="text-zinc-200">{effectiveEnv.ipv4}</code>).</li>
                    <li><strong className="text-zinc-200">Let&apos;s Encrypt ACME HTTP-01:</strong> requires port <code className="text-zinc-200">80/tcp</code> forwarded to Kestrel; great for single domain <code className="text-zinc-200">{effectiveEnv.domain}</code>.</li>
                    <li><strong className="text-zinc-200">Let&apos;s Encrypt ACME DNS-01 (Wildcard!):</strong> automatically writes <code className="text-zinc-200">_acme-challenge.{effectiveEnv.domain}</code> TXT records into <span className="text-white">Authoritative DNS Zones</span>, enabling wildcard certs like <code className="text-zinc-200">*.{effectiveEnv.domain}</code> for DoT/DoQ client aliases.</li>
                    <li><strong className="text-zinc-200">Multi-Cert SNI Matching:</strong> mark one cert for Admin UI (<code className="text-zinc-200">Set as Admin</code>) and keep separate certs for other domains or IP access (<code className="text-zinc-200">{effectiveEnv.ipv4}</code>) — Kestrel/SniCallback picks the closest SAN match automatically.</li>
                  </ul>
                </div>
              </section>
            )}

            {activeChapter === 'scripts' && (
              <section className="space-y-5">
                <header className="border-b border-[#2b2b2b] pb-3">
                  <h1 className="text-lg font-semibold text-white">
                    9. Custom C# Scripts, Roslyn IDE &amp; Complex Pipelines
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Write custom routing, threat scoring, or dynamic answer synthesis nodes compiled cleanly with Roslyn, versioned drafts, and full IntelliSense.
                  </p>
                </header>

                <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
                  <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2">
                    <h3 className="font-semibold text-white">Script Contract &amp; Attributes</h3>
                    <ul className="list-disc space-y-1 pl-4 text-zinc-400">
                      <li>Inherit from <code className="text-zinc-200">DnsScript</code> and annotate with <code className="text-zinc-200">[ScriptNode(Name, Category, Description)]</code>.</li>
                      <li>Expose UI-editable properties with <code className="text-zinc-200">[Property(Name, Description)]</code> (supports <code className="text-zinc-200">OptionSource = "DomainLists"</code> or <code className="text-zinc-200">"DnsClients"</code>).</li>
                      <li>Define multiple branches by adding <code className="text-zinc-200">public DnsScript? MyBranch &#123; get; set; &#125;</code> properties (or <code className="text-zinc-200">List&lt;DnsScript?&gt;</code> for multi-ports).</li>
                      <li>Default <code className="text-zinc-200">GlobalUsings</code> already include <code className="text-zinc-200">System</code>, <code className="text-zinc-200">System.Net</code>, <code className="text-zinc-200">System.Net.Http</code>, <code className="text-zinc-200">ARSoft.Tools.Net.Dns</code>, <code className="text-zinc-200">Mendako.Dns</code>, and <code className="text-zinc-200">Microsoft.Extensions.Logging</code>.</li>
                    </ul>
                  </div>

                  <div className="rounded border border-emerald-900/50 bg-emerald-950/20 p-4 text-xs leading-relaxed text-zinc-300 space-y-2">
                    <h3 className="font-semibold text-emerald-300">Using HTTP Safely: GetHttpClient()</h3>
                    <p className="text-zinc-300">
                      Never instantiate <code className="rounded bg-[#141414] px-1 py-0.5 text-rose-300">new HttpClient()</code> per DNS request — doing so leaks ephemeral sockets into <code className="text-zinc-200">TIME_WAIT</code>.
                    </p>
                    <p className="text-zinc-400">
                      Instead, call <code className="rounded bg-[#141414] px-1 py-0.5 text-emerald-300">using var http = GetHttpClient();</code> directly from base <code className="text-zinc-200">Script</code> (or inject <code className="text-zinc-200">IHttpClientFactory</code>). Both use managed pooled handlers with <code className="text-zinc-200">PooledConnectionLifetime = 2m</code> so sockets are reused and upstream DNS refreshes cleanly.
                    </p>
                  </div>
                </div>

                <ReadOnlyGraphPreview
                  title="Complex Custom Script Pipeline (Rate Limit + Regex Split + Custom HTTP Check)"
                  subtitle="Combines Rate Limiter, internal corporate route, and a custom C# HTTP node before Cache"
                  nodes={buildCustomScriptPipeline(effectiveEnv)}
                  heightClass="h-[360px]"
                />

                <CodeBlock
                  title="Script Example A — Subnet Split Router (OnLocal vs Next)"
                  language="csharp"
                  code={`[ScriptNode(
    Name = "Subnet Split Router",
    Category = "Routing",
    Description = "Routes clients matching SubnetPrefix to OnLocal and everyone else to Next.")]
public sealed class SubnetSplitRouterScript : DnsScript
{
    [Property(Name = "Subnet Prefix", Description = "IPv4/IPv6 prefix, e.g. 10.0. or 192.168.")]
    public string SubnetPrefix { get; set; } = "192.168.";

    [Property(Name = "On Local", Description = "Branch for local subnet clients")]
    public DnsScript? OnLocal { get; set; }

    public override ValueTask Process(DnsContext ctx, CancellationToken ct = default)
    {
        var clientIp = ctx.RemoteEndpoint?.Address.ToString() ?? string.Empty;
        if (clientIp.StartsWith(SubnetPrefix, StringComparison.Ordinal) && OnLocal is not null)
        {
            return OnLocal.Process(ctx, ct);
        }

        return Next is not null ? Next.Process(ctx, ct) : ValueTask.CompletedTask;
    }
}`}
                />

                <CodeBlock
                  title="Script Example B — Async HTTP Threat Lookup via GetHttpClient() + Bounded Cache"
                  language="csharp"
                  code={`using System.Collections.Concurrent;

[ScriptNode(
    Name = "HTTP Threat Check",
    Category = "Security",
    Description = "Queries an internal reputation API using pooled GetHttpClient() and caches verdicts.")]
public sealed class HttpThreatCheckScript(ILogger<HttpThreatCheckScript> logger) : DnsScript
{
    private readonly ConcurrentDictionary<string, bool> _verdicts = new(StringComparer.OrdinalIgnoreCase);

    [Property(Name = "Check Endpoint URL")]
    public string EndpointUrl { get; set; } = "https://security.internal.local/check?domain=";

    [Property(Name = "On Blocked", Description = "Branch invoked when API flags the domain")]
    public DnsScript? OnBlocked { get; set; }

    public override async ValueTask Process(DnsContext ctx, CancellationToken ct = default)
    {
        var domain = ctx.NormalizedDomain;
        if (!_verdicts.TryGetValue(domain, out var isBlocked))
        {
            try
            {
                using var http = GetHttpClient();
                http.Timeout = TimeSpan.FromMilliseconds(400);
                var body = await http.GetStringAsync(
                    EndpointUrl + Uri.EscapeDataString(domain), ct).ConfigureAwait(false);
                isBlocked = body.Contains("BLOCK", StringComparison.OrdinalIgnoreCase);
                if (_verdicts.Count < 10_000)
                {
                    _verdicts[domain] = isBlocked;
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Threat check error/timeout for {Domain}", domain);
                isBlocked = false;
            }
        }

        if (isBlocked)
        {
            ctx.Verdict = FilterVerdict.Block;
            if (OnBlocked is not null)
            {
                await OnBlocked.Process(ctx, ct).ConfigureAwait(false);
            }
            else
            {
                ctx.Response = ctx.CreateResponse(ReturnCode.NxDomain);
            }
            return;
        }

        if (Next is not null)
        {
            await Next.Process(ctx, ct).ConfigureAwait(false);
        }
    }
}`}
                />
              </section>
            )}
          </div>
        </main>
      </div>
    </div>
  );
}
