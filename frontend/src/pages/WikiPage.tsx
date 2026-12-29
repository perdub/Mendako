import { useEffect, useMemo, useRef, useState } from 'react';
import { useNavigate, useParams } from 'react-router-dom';
import {
  Activity,
  ArrowLeftRight,
  BookOpen,
  Boxes,
  Check,
  Code2,
  Copy,
  Database,
  Globe,
  ListFilter,
  Network,
  Search,
  Shield,
  ShieldCheck,
  Users,
  Workflow,
  Wrench,
} from 'lucide-react';
import {
  api,
  type DnsClientDto,
  type DnsZoneDto,
  type DomainListDto,
  type IngressSettingsDto,
  type ServiceStatus,
} from '../api/client';
import type { FrontendSettings } from '../settings/storage';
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
  | 'scripts'
  | 'geoip'
  | 'operations'
  | 'scenarios'
  | 'troubleshooting'
  | 'script-api'
  | 'service-addresses';

const CHAPTERS: { id: ChapterId; num: string; title: string; subtitle: string; icon: typeof Workflow }[] = [
  { id: 'overview', num: '1', title: '1. Overview & Pipeline', subtitle: 'How DNS Pipeline drives queries', icon: Workflow },
  { id: 'nodes', num: '2', title: `2. DNS Nodes (${NODE_CATALOG.length})`, subtitle: 'Properties, actions & ports', icon: Boxes },
  { id: 'zones', num: '3', title: '3. Authoritative Zones', subtitle: 'InterfaceA, delegation, TXT', icon: Globe },
  { id: 'lists', num: '4', title: '4. Domain Lists', subtitle: 'Virtual lists, !@list, Split & Merge', icon: ListFilter },
  { id: 'clients', num: '5', title: '5. Clients & Access', subtitle: 'DoH tokens, DoT/DoQ aliases, ACLs', icon: Users },
  { id: 'sni', num: '6', title: '6. SNI Proxy & HTTPS RR', subtitle: 'mendako_ingress, Type 65, IPv4/v6 auth', icon: Shield },
  { id: 'tunnels', num: '7', title: '7. L4 TCP/UDP Tunnels', subtitle: 'Port forwarding & NIC binding', icon: ArrowLeftRight },
  { id: 'certificates', num: '8', title: '8. Certificates & ACME', subtitle: 'HTTP-01, DNS-01, SAN & wildcards', icon: ShieldCheck },
  { id: 'scripts', num: '9', title: '9. Custom C# Scripts', subtitle: 'Roslyn IDE, ListManager, HTTP', icon: Code2 },
  { id: 'geoip', num: '10', title: '10. GeoIP, ASN & Spamhaus', subtitle: 'Slim MMDB, ETag & DROP feeds', icon: Database },
  { id: 'operations', num: '11', title: '11. Caching, Live UI & Logs', subtitle: 'L1/L2 cache, actions, IP intel', icon: Activity },
  { id: 'scenarios', num: '12', title: '12. End-to-End Scenarios', subtitle: '4 complete pipeline blueprints', icon: BookOpen },
  { id: 'troubleshooting', num: '13', title: '13. Troubleshooting & Security', subtitle: 'TLS, DoH, AXFR, dual-stack', icon: Wrench },
  { id: 'script-api', num: '14', title: '14. Script API & Attributes', subtitle: 'IpIntel, ListManager, ARSoft docs', icon: Code2 },
  { id: 'service-addresses', num: '15', title: '15. Service Addresses, Mirror & ECH', subtitle: '*.address, Mirror hosts, MITM & ECH', icon: Shield },
];

const NODE_CATEGORY_ORDER: NodeDocEntry['category'][] = [
  'Core',
  'Clients',
  'Security',
  'Routing',
  'Filtering',
  'Resolvers',
  'Responses',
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
  settings?: FrontendSettings;
}

export function WikiPage({ serviceStatus, settings }: WikiPageProps) {
  const { chapter } = useParams<{ chapter?: string }>();
  const navigate = useNavigate();

  const activeChapter: ChapterId = useMemo(() => {
    const raw = (chapter ?? '1').trim().toLowerCase();
    const matched = CHAPTERS.find((c) => c.num === raw || c.id === raw);
    return matched?.id ?? 'overview';
  }, [chapter]);

  const goToChapter = (ch: (typeof CHAPTERS)[number]) => {
    navigate(`/wiki/${ch.num}`);
  };

  const [nodeSearch, setNodeSearch] = useState('');
  const [activeNodeName, setActiveNodeName] = useState<string>(NODE_CATALOG[0]?.fullName ?? '');

  const [zones, setZones] = useState<DnsZoneDto[]>([]);
  const [lists, setLists] = useState<DomainListDto[]>([]);
  const [clients, setClients] = useState<DnsClientDto[]>([]);
  const [ingressSettings, setIngressSettings] = useState<IngressSettingsDto | null>(null);

  const [selectedIpv4, setSelectedIpv4] = useState<string>('');
  const [selectedIpv6, setSelectedIpv6] = useState<string>('');
  const [selectedDomain, setSelectedDomain] = useState<string>('');

  const mainScrollRef = useRef<HTMLElement>(null);
  const nodeRefs = useRef<Record<string, HTMLElement | null>>({});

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
      'dns.example.com';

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

  const delegationNameserver = useMemo(() => {
    const clean = effectiveEnv.domain.replace(/\.+$/, '');
    const labels = clean.split('.').filter(Boolean);
    if (labels.length >= 3) {
      return `ns.${labels.slice(1).join('.')}`;
    }
    return 'ns1.dns-host.example.net';
  }, [effectiveEnv.domain]);

  const filteredNodes = useMemo(() => {
    const q = nodeSearch.trim().toLowerCase();
    return NODE_CATALOG.filter((n) => {
      if (!q) return true;
      const propText = n.properties
        .map((p) => `${p.name} ${p.defaultVal ?? ''} ${p.details}`)
        .join(' ');
      const haystack = `${n.displayName} ${n.fullName} ${n.category} ${n.summary} ${n.tip} ${propText}`.toLowerCase();
      return q.split(/\s+/).every((token) => haystack.includes(token));
    });
  }, [nodeSearch]);

  const groupedNodes = useMemo(() => {
    return NODE_CATEGORY_ORDER.map((category) => ({
      category,
      items: filteredNodes.filter((n) => n.category === category),
    })).filter((g) => g.items.length > 0);
  }, [filteredNodes]);

  const orderedNodes = useMemo(
    () => groupedNodes.flatMap((g) => g.items),
    [groupedNodes],
  );

  const scrollToNode = (fullName: string) => {
    setActiveNodeName(fullName);
    nodeRefs.current[fullName]?.scrollIntoView({ behavior: 'smooth', block: 'start' });
  };

  const handleMainScroll = () => {
    if (activeChapter !== 'nodes') return;
    const container = mainScrollRef.current;
    if (!container) return;
    const topThreshold = container.getBoundingClientRect().top + 110;
    let current = orderedNodes[0]?.fullName ?? '';
    for (const node of orderedNodes) {
      const el = nodeRefs.current[node.fullName];
      if (!el) continue;
      if (el.getBoundingClientRect().top <= topThreshold) {
        current = node.fullName;
      }
    }
    if (current && current !== activeNodeName) {
      setActiveNodeName(current);
    }
  };

  useEffect(() => {
    mainScrollRef.current?.scrollTo({ top: 0 });
    if (activeChapter === 'nodes' && orderedNodes[0]) {
      setActiveNodeName(orderedNodes[0].fullName);
    }
  }, [activeChapter]);

  return (
    <div className="flex min-h-0 flex-1 overflow-hidden bg-[#1e1e1e] text-[#cccccc]">
      {/* Left chapter sidebar */}
      <aside className="hidden w-72 shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] p-3 md:flex">
        <nav className="flex-1 space-y-1 overflow-y-auto pr-1">
          {CHAPTERS.map((ch) => {
            const Icon = ch.icon;
            const active = activeChapter === ch.id;
            return (
              <button
                key={ch.id}
                type="button"
                onClick={() => goToChapter(ch)}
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
            <span>Host Context</span>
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
                placeholder="dns.example.com"
                className="w-40 rounded border border-[#333] bg-[#1e1e1e] px-2 py-1 font-mono text-[11px] text-white focus:border-[var(--accent)] focus:outline-none"
              />
            )}
          </label>
        </div>

        <div className="flex min-h-0 flex-1 overflow-hidden">
          <main
            ref={mainScrollRef}
            onScroll={handleMainScroll}
            className="min-h-0 flex-1 overflow-y-auto p-5 md:p-7"
          >
            <div className="mx-auto max-w-5xl space-y-6">
              {/* Mobile chapter pills */}
              <div className="flex flex-wrap gap-1.5 md:hidden">
                {CHAPTERS.map((ch) => (
                  <button
                    key={ch.id}
                    type="button"
                    onClick={() => goToChapter(ch)}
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
                      1. Getting Started &amp; Pipeline Model
                    </h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      Every DNS query enters through the DNS Pipeline graph first, then interacts with Zones, Domain Lists, Clients, SNI Proxy, and Tunnels.
                    </p>
                  </header>

                  <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
                    <div className="space-y-2 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                      <h3 className="font-semibold text-white">Pipeline Execution Rules</h3>
                      <p className="text-zinc-400">
                        Mendako evaluates incoming packets against the active directed graph saved on the{' '}
                        <span className="text-white">DNS Pipeline</span> page rather than static config blocks.
                      </p>
                      <div className="space-y-1.5 text-zinc-400">
                        <div>
                          <code className="text-zinc-200">DNS Entry</code> accepts UDP/TCP on port{' '}
                          <code className="text-zinc-200">53</code>, DoT/DoQ on port{' '}
                          <code className="text-zinc-200">853</code>, and DoH at{' '}
                          <code className="text-zinc-200">/dns-query</code>.
                        </div>
                        <div>
                          Router nodes (<code className="text-zinc-200">Route by Domain List</code>,{' '}
                          <code className="text-zinc-200">Check Client</code>,{' '}
                          <code className="text-zinc-200">Route by Regex</code>) only branch between ports. They do not block or write answers by themselves.
                        </div>
                        <div>
                          Response nodes (<code className="text-zinc-200">Block / Static Response</code>, resolvers) write{' '}
                          <code className="text-zinc-200">DnsContext.Response</code> and stop the branch unless{' '}
                          <code className="text-zinc-200">ContinueToNext</code> is enabled.
                        </div>
                      </div>
                    </div>

                    <div className="space-y-2 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                      <h3 className="font-semibold text-white">Initial Server Setup Order</h3>
                      <ol className="list-decimal space-y-1.5 pl-4 text-zinc-400">
                        <li>Issue or import a TLS certificate under <span className="text-white">Certificates</span> for <code className="text-zinc-200">{effectiveEnv.domain}</code>.</li>
                        <li>Enable DNS listeners in <span className="text-white">Settings / DNS</span> and open ports <code className="text-zinc-200">53</code>, <code className="text-zinc-200">80</code>, <code className="text-zinc-200">443</code>, <code className="text-zinc-200">853</code> on the host firewall.</li>
                        <li>Create entries in <span className="text-white">DNS Zones</span>, <span className="text-white">Domain Lists</span>, and <span className="text-white">Clients</span> as needed.</li>
                        <li>Wire nodes in <span className="text-white">DNS Pipeline</span> and click <span className="text-white">Save &amp; Apply</span>.</li>
                        <li>Configure L4/TLS forwarding in <span className="text-white">SNI Proxy</span> and <span className="text-white">Tunnels</span> if routing HTTP/TLS/QUIC or raw ports.</li>
                      </ol>
                    </div>
                  </div>

                  <ReadOnlyGraphPreview
                    title="Standard Production DNS Pipeline"
                    subtitle={`Serves zone ${effectiveEnv.domain} before forwarding misses to DoT upstreams`}
                    nodes={buildOverviewPipeline(effectiveEnv)}
                    settings={settings}
                  />

                  <CodeBlock
                    title={`Check listeners on ${effectiveEnv.ipv4} / ${effectiveEnv.domain}`}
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
                      2. Built-In DNS Nodes ({NODE_CATALOG.length})
                    </h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      Properties, defaults, and outgoing branches for every built-in script in{' '}
                      <code className="text-zinc-200">Mendako.Scripts.Default.Dns</code>.
                    </p>
                  </header>

                  {/* Search bar on compact screens where right aside is hidden */}
                  <div className="relative lg:hidden">
                    <Search className="pointer-events-none absolute left-2.5 top-2 h-3.5 w-3.5 text-zinc-500" />
                    <input
                      type="text"
                      value={nodeSearch}
                      onChange={(e) => setNodeSearch(e.target.value)}
                      placeholder="Search nodes..."
                      className="w-full rounded border border-[#333] bg-[#181818] py-1.5 pl-8 pr-3 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>

                  <div className="space-y-6">
                    {groupedNodes.map((group) => (
                      <div key={group.category} className="space-y-3">
                        <div className="border-b border-[#262626] pb-1 text-[11px] font-semibold uppercase tracking-wider text-zinc-400">
                          {group.category}
                        </div>
                        {group.items.map((n) => (
                          <article
                            key={n.fullName}
                            ref={(el) => {
                              nodeRefs.current[n.fullName] = el;
                            }}
                            className="scroll-mt-4 rounded border border-[#2b2b2b] bg-[#181818] p-4"
                          >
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
                              {n.outputs.length > 0 ? (
                                n.outputs.map((o) => (
                                  <span key={o} className="rounded bg-[#252525] px-2 py-0.5 font-mono text-emerald-300">
                                    {o}
                                  </span>
                                ))
                              ) : (
                                <span className="rounded bg-[#252525] px-2 py-0.5 font-mono text-zinc-400">
                                  Terminal (none)
                                </span>
                              )}
                            </div>

                            {Boolean(n.liveControls?.length || n.actions?.length) && (
                              <div className="mt-2 flex flex-wrap items-center gap-1.5 text-[10px]">
                                {n.liveControls?.map((c) => (
                                  <span
                                    key={c}
                                    className="rounded border border-sky-800/60 bg-sky-950/30 px-2 py-0.5 font-mono text-sky-300"
                                  >
                                    {c}
                                  </span>
                                ))}
                                {n.actions?.map((a) => (
                                  <span
                                    key={a}
                                    className="rounded border border-amber-800/60 bg-amber-950/30 px-2 py-0.5 font-mono text-amber-300"
                                  >
                                    Action: {a}
                                  </span>
                                ))}
                              </div>
                            )}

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
                                        <td className="px-2.5 py-1.5 font-mono text-amber-300">{p.defaultVal ?? '-'}</td>
                                        <td className="px-2.5 py-1.5 text-zinc-400">{p.details}</td>
                                      </tr>
                                    ))}
                                  </tbody>
                                </table>
                              </div>
                            )}

                            <p className="mt-2.5 text-[11px] text-zinc-400">
                              <span className="font-medium text-zinc-300">Note:</span> {n.tip}
                            </p>
                          </article>
                        ))}
                      </div>
                    ))}

                    {orderedNodes.length === 0 && (
                      <div className="py-12 text-center text-xs text-zinc-500">
                        No nodes match &ldquo;{nodeSearch}&rdquo;.
                      </div>
                    )}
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
                      Serve authoritative records (A, AAAA, TXT, CNAME, MX, SRV, CAA, dynamic InterfaceA/AAAA, and ACME DNS-01) directly from Mendako.
                    </p>
                  </header>

                  <div className="space-y-2.5 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">Hello World: First Authoritative Record</h3>
                    <ol className="list-decimal space-y-1.5 pl-4 text-zinc-400">
                      <li>Open <span className="text-white">DNS Zones</span> and create zone <code className="text-zinc-200">{effectiveEnv.domain}</code> with Primary NS <code className="text-zinc-200">{delegationNameserver}</code> and RNAME <code className="text-zinc-200">hostmaster.{effectiveEnv.domain}</code>.</li>
                      <li>Add a TXT record with Name <code className="text-zinc-200">@</code>, TTL <code className="text-zinc-200">60</code>, and value <code className="text-emerald-300">"hello world"</code>. New records default to <code className="text-zinc-200">InterfaceA</code> (<code className="text-zinc-200">auto</code>) so your host&apos;s live IPv4 is served automatically without hardcoding addresses.</li>
                      <li>In <span className="text-white">DNS Pipeline</span>, place <span className="text-white">Authoritative DNS (Zones)</span> after <code className="text-zinc-200">Anti-Amplification</code> and wire its <code className="text-zinc-200">Fallback</code> output to <code className="text-zinc-200">DNS Cache</code>.</li>
                      <li>Query your server directly with <code className="text-zinc-200">+norecurse</code> to confirm the <code className="text-zinc-200">aa</code> (authoritative answer) flag appears.</li>
                    </ol>
                  </div>

                  <div className="space-y-2.5 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">Parent Zone Delegation (External Nameserver Host)</h3>
                    <p className="text-zinc-400">
                      Point your registrar or parent DNS zone (with proxy mode disabled / DNS-only) at a nameserver hostname outside the delegated zone itself, such as{' '}
                      <code className="text-zinc-200">{delegationNameserver}</code>. That avoids circular glue records inside <code className="text-zinc-200">{effectiveEnv.domain}</code>. Glue A/AAAA records at the parent are only needed when the NS hostname lives inside the delegated zone itself.
                    </p>
                    <CodeBlock
                      title="Parent Zone Delegation Records"
                      language="zone"
                      code={`# Outside the delegated zone (${delegationNameserver}):
${delegationNameserver}.   IN  A     ${effectiveEnv.ipv4}
${delegationNameserver}.   IN  AAAA  ${effectiveEnv.ipv6}

# Delegate ${effectiveEnv.domain} to that host:
${effectiveEnv.domain}.       IN  NS    ${delegationNameserver}.`}
                    />
                  </div>

                  <div className="space-y-2.5 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">Static vs Dynamic Interface Records</h3>
                    <div className="space-y-1.5 text-zinc-400">
                      <div>
                        <span className="text-zinc-200">Static records:</span> use <code className="text-zinc-200">@</code> for apex, <code className="text-zinc-200">*</code> for wildcards, or host labels like <code className="text-zinc-200">www</code> (for example <code className="text-zinc-200">@ A {effectiveEnv.ipv4}</code> and <code className="text-zinc-200">@ AAAA {effectiveEnv.ipv6}</code>).
                      </div>
                      <div>
                        <span className="text-zinc-200">Dynamic interface binding:</span> add <code className="text-emerald-300">InterfaceA</code> or <code className="text-emerald-300">InterfaceAAAA</code> with value <code className="text-zinc-200">{effectiveEnv.interfaceName}</code> (or leave empty to track the primary public interface). Mendako resolves the current NIC address on each answer.
                      </div>
                      <div>
                        <span className="text-zinc-200">UTF-8 &amp; long TXT records:</span> <code className="text-emerald-300">TXT</code> values support full UTF-8 (Cyrillic, emoji, symbols), automatic <code className="text-zinc-200">&lt;=255</code>-byte chunking on UTF-8 boundaries, and multi-part quoted strings like <code className="text-zinc-200">"part 1" "part 2"</code>. Upstream <code className="text-zinc-200">TXT</code> replies over UDP, TCP, DoT, and DoH also preserve raw UTF-8 bytes without ASCII <code className="text-zinc-200">?</code> replacement.
                      </div>
                    </div>
                  </div>

                  <CodeBlock
                    title="Verify authoritative TXT and 0x20 casing replies"
                    language="bash"
                    code={`# Local hello-world check against host IP:
dig @${effectiveEnv.ipv4} ${effectiveEnv.domain} TXT +norecurse
dig @${effectiveEnv.ipv4} dNs.${effectiveEnv.domain.toUpperCase()} A +norecurse

# Check delegated resolution through a public resolver:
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
                      How Mendako structures domain filtering across DNS nodes and SNI Proxy rules.
                    </p>
                  </header>

                  <div className="space-y-3 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">
                      Core Rule: In Mendako, we filter strictly through virtual lists
                    </h3>
                    <p className="text-zinc-400">
                      Neither <code className="text-zinc-200">DNS Pipeline</code> filtering nodes nor <code className="text-zinc-200">SNI Proxy</code> rules store inline domain blocklists of their own. All domain matching points to a named virtual <span className="text-white">Domain List</span> created on the <span className="text-white">Domain Lists</span> page.
                    </p>
                    <div className="grid grid-cols-1 gap-3 pt-1 md:grid-cols-2">
                      <div className="rounded border border-[#2b2b2b] bg-[#141414] p-3">
                        <div className="font-medium text-white">What a virtual list is</div>
                        <p className="mt-1 text-[11px] text-zinc-400">
                          A single text document that combines external blocklist URLs, standalone domains or wildcards (<code className="text-zinc-200">*.doubleclick.net</code>), <code className="text-zinc-200">!</code> exceptions, <code className="text-zinc-200">@list:</code> includes of other virtual lists, and <code className="text-zinc-200"># @section</code> jump markers. Mendako compiles all entries in the background into one lock-free <code className="text-zinc-200">FlatDomainTrie</code>.
                        </p>
                      </div>
                      <div className="rounded border border-[#2b2b2b] bg-[#141414] p-3">
                        <div className="font-medium text-white">Why everything routes through lists</div>
                        <p className="mt-1 text-[11px] text-zinc-400">
                          One list can be reused across <code className="text-zinc-200">Route by Domain List</code>, <code className="text-zinc-200">Split &amp; Merge</code>, and <code className="text-zinc-200">SNI Proxy</code> routes at once. External URL refreshes swap the compiled trie atomically without touching the pipeline graph, and duplicate domains across included <code className="text-zinc-200">@list:</code> targets are deduplicated automatically.
                        </p>
                      </div>
                    </div>

                    <CodeBlock
                      title={`Virtual Domain List "${effectiveEnv.listName}" (Includes, Exclusions & Full-List/URL Exceptions)`}
                      language="text"
                      code={`# @section External Blocklists
https://raw.githubusercontent.com/hagezi/dns-blocklists/main/wildcard/pro.mini-onlydomains.txt
https://small.oisd.nl/domainswild2

# @section Include Another Virtual List
@list:custom-corporate-ads

# @section Custom Domains and Single Exceptions
tracking.${effectiveEnv.domain}
*.doubleclick.net

# Single-domain exception (overrides matches from external URLs and @list includes):
!analytics-safe.${effectiveEnv.domain}

# Exclude an ENTIRE virtual list (whitelists every domain inside "allowlist"):
!@list:allowlist

# Exclude an ENTIRE external allowlist URL:
!https://raw.githubusercontent.com/anudeepND/whitelist/master/domains/whitelist.txt`}
                    />

                    <div className="space-y-2 rounded border border-[#2b2b2b] bg-[#141414] p-3 text-[11px] leading-relaxed text-zinc-300">
                      <div className="font-medium text-white">How blocking + unblocking works (3 patterns)</div>
                      <ol className="list-decimal space-y-1 pl-4 text-zinc-400">
                        <li>
                          <span className="text-zinc-200">Single list with exceptions:</span> put blocklists, domains, and <code className="text-emerald-300">!</code> rules (single domain, <code className="text-emerald-300">!@list:allowlist</code>, or <code className="text-emerald-300">!https://...</code>) inside one virtual list. Exceptions always win in the compiled <code className="text-zinc-200">FlatDomainTrie</code>.
                        </li>
                        <li>
                          <span className="text-zinc-200">Two chained nodes:</span> place <code className="text-zinc-200">Route by Domain List (allowlist)</code> first with <code className="text-zinc-200">Match</code> connected directly to Cache/Upstream and <code className="text-zinc-200">NoMatch</code> connected to <code className="text-zinc-200">Route by Domain List (blocklist)</code>.
                        </li>
                        <li>
                          <span className="text-zinc-200">Split &amp; Merge Branches:</span> run Allow and Block branches in parallel/sequence with <code className="text-zinc-200">Mark Verdict</code> and set Merge Mode to <code className="text-zinc-200">AllowOverridesBlock</code>.
                        </li>
                      </ol>
                      <p className="text-zinc-400">
                        All nodes referencing the same list share a single immutable <code className="text-zinc-200">FlatDomainTrie</code> inside <code className="text-zinc-200">DomainListStore</code>. Updates build a new snapshot in the background and swap it atomically via <code className="text-zinc-200">Interlocked.Exchange</code>, so concurrent DNS queries never lock or see partial data.
                      </p>
                    </div>
                  </div>

                  <ReadOnlyGraphPreview
                    title="Filtering + Split & Merge Pattern"
                    subtitle="Route by Domain List routes blocked names to NXDOMAIN; Split & Merge evaluates Allow and Block branches"
                    nodes={buildFilteringPipeline(effectiveEnv)}
                    settings={settings}
                    heightClass="h-[430px]"
                  />
                </section>
              )}

              {activeChapter === 'clients' && (
                <section className="space-y-5">
                  <header className="border-b border-[#2b2b2b] pb-3">
                    <h1 className="text-lg font-semibold text-white">
                      5. Clients, Encrypted Tokens &amp; Access Control
                    </h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      Identify devices by DoH path token, DoT/DoQ SNI alias, or source IP/CIDR, then branch or enforce access inside the pipeline.
                    </p>
                  </header>

                  <div className="space-y-2.5 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">Client Identification Methods</h3>
                    <div className="space-y-2 text-zinc-400">
                      <div>
                        <span className="font-medium text-zinc-200">DoH Token Path:</span> client <code className="text-zinc-200">{effectiveEnv.clientName}</code> sends queries to{' '}
                        <code className="text-emerald-300">https://{effectiveEnv.domain}/{effectiveEnv.clientToken}/dns-query</code>.
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">DoT / DoQ Subdomain Alias:</span> assign <code className="text-zinc-200">{effectiveEnv.clientAlias}</code> alongside a wildcard certificate (<code className="text-zinc-200">*.{effectiveEnv.domain}</code>) and wildcard DNS record (<code className="text-zinc-200">* A {effectiveEnv.ipv4}</code>) so DoT and DoQ identify the device from TLS SNI.
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">External Domain Delegation:</span> point any external domain at your server IP (or via CNAME) and add it to the client&apos;s allowed domains list.
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">Cache Ordering:</span> place <code className="text-zinc-200">Identify Client</code> and <code className="text-zinc-200">Check Client</code> before <code className="text-zinc-200">DNS Cache</code> so unauthorized requests are rejected before reading cached answers.
                      </div>
                    </div>
                  </div>

                  <ReadOnlyGraphPreview
                    title="Authenticated Client Pipeline (Identify -> Check -> Zones / Cache)"
                    subtitle="Unauthorized queries branch directly to Refused before reaching Cache or Zones"
                    nodes={buildClientsZonesPipeline(effectiveEnv)}
                    settings={settings}
                  />

                  <CodeBlock
                    title={`Test client "${effectiveEnv.clientName}" over DoH and DoT`}
                    language="bash"
                    code={`# Authenticated DoH endpoint using token "${effectiveEnv.clientToken}":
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
                      6. SNI Proxy (mendako_ingress), HTTPS Records &amp; IPv4/IPv6 Auth
                    </h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      Pair Rust TLS/QUIC SNI proxying with DNS Type 65 HTTPS records, IPv4 pool binding, stateless /67 IPv6 HMAC addresses, and Alt-Ports.
                    </p>
                  </header>

                  <div className="space-y-2.5 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">Step 1. Configure mendako_ingress Settings &amp; Rules</h3>
                    <div className="space-y-2 text-zinc-400">
                      <div>
                        <span className="font-medium text-zinc-200">Edge listeners:</span> <code className="text-zinc-200">mendako_ingress</code> binds <code className="text-zinc-200">:80/tcp</code>, <code className="text-zinc-200">:443/tcp</code> (TLS ClientHello peek), and <code className="text-zinc-200">:443/udp</code> (QUIC v1/v2 Initial header decrypt + SNI peek).
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">Kestrel loopback route:</span> keep high-priority routes for <code className="text-zinc-200">{effectiveEnv.domain}</code> and your Admin hostname targeting <code className="text-zinc-200">Kestrel</code> so the web UI and DoH stay reachable on port 443.
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">Default policy:</span> leave <code className="text-zinc-200">defaultPolicy = Drop</code> (or enable <code className="text-emerald-300">defaultDynamicRequireAuth = true</code> with <code className="text-zinc-200">DynamicSni</code>) so unauthorized scanners cannot use the node as an open proxy or trigger SSRF.
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">Rule targets:</span> match by regex or virtual <span className="text-white">Domain List</span> to route traffic to <code className="text-zinc-200">Upstream</code> (e.g. Nginx with optional PROXY protocol v1/v2), <code className="text-zinc-200">SOCKS5</code> (such as Tor <code className="text-zinc-200">127.0.0.1:9050</code> for <code className="text-zinc-200">\.onion$</code>), or <code className="text-zinc-200">DynamicOrigin</code> (DoT resolution).
                      </div>
                    </div>
                  </div>

                  <div className="space-y-2.5 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">Step 2. 3-Tier Authorization (IPv4 Subnet, IPv6 /67 HMAC &amp; Alt-Port)</h3>
                    <div className="grid grid-cols-1 gap-3 md:grid-cols-3">
                      <div className="rounded border border-[#2f2f2f] bg-[#141414] p-3">
                        <div className="font-semibold text-emerald-300">Tier 1 · Stateless IPv6 /67 HMAC</div>
                        <p className="mt-1 text-[11px] text-zinc-400">
                          Assign a <code className="text-zinc-200">{effectiveEnv.ipv6Prefix}</code> prefix with fixed top and bottom interface-ID bits (for example 8 top + 8 bottom bits fixed). DNS encodes HMAC-SHA256 for the current time bucket and SNI into the remaining IID bits; Rust checks <code className="text-zinc-200">[t-1, t, t+1]</code> without storing session state.
                        </p>
                      </div>
                      <div className="rounded border border-[#2f2f2f] bg-[#141414] p-3">
                        <div className="font-semibold text-sky-300">Tier 2 · IPv4 Subnet &amp; Whitelist</div>
                        <p className="mt-1 text-[11px] text-zinc-400">
                          Configure <code className="text-zinc-200">IPv4 Subnet</code> (such as <code className="text-zinc-200">{effectiveEnv.ipv4Subnet}</code>). When an authorized DoH/DoT/DoQ client resolves a proxied domain through <code className="text-zinc-200">HTTPS / SNI Proxy Target</code>, Mendako calls <code className="text-zinc-200">edge_allow_client</code> (sliding TTL, CGNAT-aware) and answers from the IPv4 pool.
                        </p>
                      </div>
                      <div className="rounded border border-[#2f2f2f] bg-[#141414] p-3">
                        <div className="font-semibold text-amber-300">Tier 3 · Alt-Port HTTPS Hints</div>
                        <p className="mt-1 text-[11px] text-zinc-400">
                          Configure <code className="text-zinc-200">alt_tls_listen</code> and <code className="text-zinc-200">alt_quic_listen</code> (for example <code className="text-zinc-200">:23443</code>). The DNS node publishes RFC 9460 <code className="text-zinc-200">HTTPS (Type 65)</code> records with <code className="text-zinc-200">alpn=h2,h3</code>, <code className="text-zinc-200">port=23443</code>, and <code className="text-zinc-200">ipv4hint/ipv6hint</code>.
                        </p>
                      </div>
                    </div>
                  </div>

                  <ReadOnlyGraphPreview
                    title="Complete DNS-to-SNI-Proxy Pipeline"
                    subtitle={`Routes "${effectiveEnv.listName}" queries to HTTPS / SNI Proxy Target with ${effectiveEnv.ipv4Subnet} & ${effectiveEnv.ipv6Prefix}`}
                    nodes={buildSniProxyPipeline(effectiveEnv)}
                    settings={settings}
                  />

                  <CodeBlock
                    title="Verify Type 65 HTTPS and A/AAAA answers for proxied domains"
                    language="bash"
                    code={`# Query your authenticated DoH endpoint for HTTPS (Type 65) + AAAA hints:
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
                      Forward arbitrary TCP and UDP ports through mendako_ingress with per-NIC outbound binding and hot updates.
                    </p>
                  </header>

                  <div className="space-y-2.5 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">Tunnel Fields Reference</h3>
                    <div className="space-y-2 text-zinc-400">
                      <div>
                        <span className="font-medium text-zinc-200">Listen Endpoint:</span> bind a specific interface IP such as <code className="text-zinc-200">{effectiveEnv.ipv4}:9339</code> or wildcard <code className="text-zinc-200">[::]:9339</code>.
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">Protocol:</span> <code className="text-zinc-200">Tcp</code>, <code className="text-zinc-200">Udp</code>, or <code className="text-zinc-200">Both</code>.
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">Target:</span> destination hostname or <code className="text-zinc-200">ip:port</code> (e.g. <code className="text-zinc-200">game.example.com:9339</code>).
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">Outbound Bind IP:</span> choose an interface IP stored in <code className="text-zinc-200">NetworkInterfaces</code> (such as IPv6 <code className="text-zinc-200">{effectiveEnv.ipv6}</code> on multi-homed hosts).
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">PROXY Protocol:</span> supported on TCP tunnels; skipped on raw UDP forwarding so game and VoIP payloads stay unmodified.
                      </div>
                    </div>
                  </div>

                  <CodeBlock
                    title="Equivalent Tunnel Configuration (Game TCP + UDP Port)"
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
                      8. Certificates, Admin TLS &amp; ACME
                    </h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      Issue separate TLS certificates for the web admin panel (domain or raw IP) and public DNS/DoT/DoQ endpoints via SNI selection.
                    </p>
                  </header>

                  <div className="space-y-2.5 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">Provisioning Options &amp; SNI Selection</h3>
                    <div className="space-y-2 text-zinc-400">
                      <div>
                        <span className="font-medium text-zinc-200">Self-Signed Generation:</span> the <span className="text-white">Generate</span> dialog suggests hostnames from <span className="text-white">DNS Zones</span> (<code className="text-zinc-200">{effectiveEnv.domain}</code>, <code className="text-zinc-200">*.{effectiveEnv.domain}</code>) and live host IPs (<code className="text-zinc-200">{effectiveEnv.ipv4}</code>) so IP-based admin access avoids CN mismatches.
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">ACME HTTP-01:</span> validates single domains like <code className="text-zinc-200">{effectiveEnv.domain}</code> over port <code className="text-zinc-200">80/tcp</code> routed to Kestrel.
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">ACME DNS-01 (Wildcard):</span> inserts <code className="text-zinc-200">_acme-challenge.{effectiveEnv.domain}</code> TXT records into <span className="text-white">Authoritative DNS Zones</span> automatically, issuing <code className="text-zinc-200">*.{effectiveEnv.domain}</code> for DoT/DoQ client aliases.
                      </div>
                      <div>
                        <span className="font-medium text-zinc-200">Multi-Certificate Matching:</span> designate one certificate as <code className="text-zinc-200">Admin</code> while keeping public domain certificates active; Kestrel&apos;s SNI callback selects the matching SAN per handshake.
                      </div>
                    </div>
                  </div>
                </section>
              )}

              {activeChapter === 'scripts' && (
                <section className="space-y-5">
                  <header className="border-b border-[#2b2b2b] pb-3">
                    <h1 className="text-lg font-semibold text-white">
                      9. Custom C# Scripts &amp; Roslyn IDE
                    </h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      Author custom pipeline nodes in C# with IntelliSense, versioned drafts, and pooled HTTP clients.
                    </p>
                  </header>

                  <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
                    <div className="space-y-2 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                      <h3 className="font-semibold text-white">Script Contract &amp; Attributes</h3>
                      <div className="space-y-1.5 text-zinc-400">
                        <div>
                          Inherit <code className="text-zinc-200">DnsScript</code> and decorate the class with <code className="text-zinc-200">[ScriptNode(Name, Category, Description)]</code>.
                        </div>
                        <div>
                          Expose configurable properties with <code className="text-zinc-200">[Property(Name, Description)]</code> (optional <code className="text-zinc-200">OptionSource = "DomainLists"</code> or <code className="text-zinc-200">"DnsClients"</code>).
                        </div>
                        <div>
                          Add output handles using <code className="text-zinc-200">public DnsScript? BranchName &#123; get; set; &#125;</code> or <code className="text-zinc-200">List&lt;DnsScript?&gt;</code> for multi-branch nodes.
                        </div>
                        <div>
                          Default <code className="text-zinc-200">GlobalUsings</code> include <code className="text-zinc-200">System</code>, <code className="text-zinc-200">System.Net</code>, <code className="text-zinc-200">System.Net.Http</code>, <code className="text-zinc-200">ARSoft.Tools.Net.Dns</code>, <code className="text-zinc-200">Mendako.Dns</code>, and <code className="text-zinc-200">Microsoft.Extensions.Logging</code>.
                        </div>
                      </div>
                    </div>

                    <div className="space-y-2 rounded border border-emerald-900/50 bg-emerald-950/20 p-4 text-xs leading-relaxed text-zinc-300">
                      <h3 className="font-semibold text-emerald-300">HTTP Connections: GetHttpClient()</h3>
                      <p className="text-zinc-300">
                        Avoid calling <code className="rounded bg-[#141414] px-1 py-0.5 text-rose-300">new HttpClient()</code> per DNS request, which exhausts ephemeral sockets in <code className="text-zinc-200">TIME_WAIT</code>.
                      </p>
                      <p className="text-zinc-400">
                        Call <code className="rounded bg-[#141414] px-1 py-0.5 text-emerald-300">using var http = GetHttpClient();</code> from base <code className="text-zinc-200">Script</code> (or inject <code className="text-zinc-200">IHttpClientFactory</code>). Both draw from a pooled <code className="text-zinc-200">SocketsHttpHandler</code> with <code className="text-zinc-200">PooledConnectionLifetime = 2m</code>.
                      </p>
                    </div>

                    <div className="space-y-2 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                      <h3 className="font-semibold text-white">Inline Canvas Controls: ShowOnNode &amp; Live</h3>
                      <p className="text-zinc-400">
                        Any <code className="text-zinc-200">enum</code> or <code className="text-zinc-200">bool</code> property decorated with{' '}
                        <code className="rounded bg-[#141414] px-1 py-0.5 text-emerald-300">[Property(ShowOnNode = true, Live = true)]</code>{' '}
                        renders directly inside the node card on the DNS Pipeline canvas (segmented buttons for up to 4 enum values, a dropdown for more, or an ON/OFF toggle for booleans). When no structural edits are pending, toggling calls{' '}
                        <code className="text-zinc-200">POST /api/pipeline/live-property</code> to update the running node in place and persist to SQLite without clearing caches or reconnecting upstreams.
                      </p>
                      <p className="text-zinc-400">
                        If an inline enum value matches an outgoing link property name (for example <code className="text-zinc-200">BranchA</code>, <code className="text-zinc-200">BranchB</code>, or <code className="text-zinc-200">Bypass</code> for <code className="text-zinc-200">Next</code>), the canvas automatically highlights the active wire and dims inactive branches. Adding sibling string properties named <code className="text-zinc-200">&lt;Option&gt;Label</code> customizes the button text.
                      </p>
                      <p className="text-zinc-400">
                        Read-only metrics use <code className="rounded bg-[#141414] px-1 py-0.5 text-emerald-300">[Property(ReadOnly = true, ShowOnNode = true)]</code> (for example <code className="text-zinc-200">L1 Entries</code> on <code className="text-zinc-200">DNS Cache</code> and <code className="text-zinc-200">ASN Ranges</code> on <code className="text-zinc-200">IP / CIDR / ASN Filter</code>). Methods marked with <code className="rounded bg-[#141414] px-1 py-0.5 text-emerald-300">[NodeAction(Label = "Clear Cache")]</code> render directly as buttons on the card and call <code className="text-zinc-200">POST /api/pipeline/action</code>.
                      </p>
                    </div>

                    <div className="space-y-2 rounded border border-sky-900/50 bg-sky-950/20 p-4 text-xs leading-relaxed text-zinc-300">
                      <h3 className="font-semibold text-sky-300">Dynamic List Management: ListManager (IListManager)</h3>
                      <p className="text-zinc-300">
                        Scripts can inspect and modify virtual domain lists at runtime via the inherited <code className="rounded bg-[#141414] px-1 py-0.5 text-sky-300">ListManager</code> property (<code className="text-zinc-200">GetList(nameOrId)</code> returns <code className="text-zinc-200">IMendakoList?</code> with <code className="text-zinc-200">GetEntries()</code>, <code className="text-zinc-200">AddAsync(line)</code>, and <code className="text-zinc-200">RemoveAsync(line)</code>). Changes persist to SQLite and coalesce into a debounced atomic <code className="text-zinc-200">FlatDomainTrie</code> rebuild.
                      </p>
                    </div>
                  </div>

                  <CodeBlock
                    title="Script Example B: Dynamic List Tagging (.force / .enablesni)"
                    language="csharp"
                    code={`[ScriptNode(
    Name = "Dynamic Force/SNI List Switcher",
    Category = "Examples",
    Description = "Appends .force or .enablesni domains into virtual lists at runtime via IListManager.")]
public sealed class DynamicListTagScript : DnsScript
{
    [Property(Name = "Force List Name")]
    public string ForceListName { get; set; } = "force-list";

    [Property(Name = "SNI List Name")]
    public string SniListName { get; set; } = "sni-enabled";

    public override async ValueTask Process(DnsContext ctx, CancellationToken ct = default)
    {
        var domain = ctx.NormalizedDomain?.TrimEnd('.');
        if (!string.IsNullOrEmpty(domain) && ListManager is not null)
        {
            if (domain.EndsWith(".force", StringComparison.OrdinalIgnoreCase))
            {
                var target = domain[..^".force".Length];
                var list = ListManager.GetList(ForceListName);
                if (list is not null)
                    await list.AddAsync(target, ct);
            }
            else if (domain.EndsWith(".enablesni", StringComparison.OrdinalIgnoreCase))
            {
                var target = domain[..^".enablesni".Length];
                var list = ListManager.GetList(SniListName);
                if (list is not null)
                    await list.AddAsync(target, ct);
            }
        }

        if (Next is not null)
            await Next.Process(ctx, ct);
    }
}`}
                  />

                  <CodeBlock
                    title="Script Example A: Minimal Hello World (TXT Responder)"
                    language="csharp"
                    code={`[ScriptNode(
    Name = "Hello World",
    Category = "Examples",
    Description = "Answers TXT queries for hello.* with \\"hello world\\" and forwards everything else.")]
public sealed class HelloWorldScript : DnsScript
{
    public override ValueTask Process(DnsContext ctx, CancellationToken ct = default)
    {
        var question = ctx.Request?.Questions.FirstOrDefault();
        if (question is { RecordType: RecordType.Txt } &&
            question.Name.ToString().StartsWith("hello.", StringComparison.OrdinalIgnoreCase))
        {
            var response = ctx.CreateResponse(ReturnCode.NoError);
            response.AnswerRecords.Add(new TxtRecord(question.Name, 60, "hello world"));
            ctx.Response = response;
            return ValueTask.CompletedTask;
        }

        return Next is not null ? Next.Process(ctx, ct) : ValueTask.CompletedTask;
    }
}`}
                  />

                  <ReadOnlyGraphPreview
                    title="Complex Custom Script Pipeline (Rate Limit + Regex Split + Custom HTTP Check)"
                    subtitle="Combines Rate Limiter, internal corporate route, and a custom C# HTTP node before Cache"
                    nodes={buildCustomScriptPipeline(effectiveEnv)}
                    settings={settings}
                    heightClass="h-[360px]"
                  />

                  <CodeBlock
                    title="Script Example B: Subnet Split Router (OnLocal vs Next)"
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
                    title="Script Example C: Async HTTP Threat Lookup via GetHttpClient()"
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

              {activeChapter === 'geoip' && (
                <section className="space-y-5">
                  <header className="border-b border-[#2b2b2b] pb-3">
                    <h1 className="text-lg font-semibold text-white">
                      10. GeoIP, ASN &amp; Spamhaus DROP
                    </h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      Local memory-mapped IP intelligence powered by the slim <code className="text-zinc-200">perdub/Merged-IP-Data</code> MMDB release plus independent Spamhaus DROP feeds.
                    </p>
                  </header>

                  <div className="grid grid-cols-1 gap-3 md:grid-cols-2 text-xs leading-relaxed text-zinc-300">
                    <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2">
                      <h3 className="font-semibold text-white">Slim MMDB (GeoIpDatabaseStore)</h3>
                      <p className="text-zinc-400">
                        Downloads <code className="text-zinc-200">Merged-IP.mmdb</code> (~56 MiB) in the background on first start without blocking DNS startup. The database strips non-English names, timezones, coordinates, postal codes, subdivisions, and continent records, keeping only:
                      </p>
                      <ul className="list-disc space-y-1 pl-4 text-[11px] text-zinc-400">
                        <li><code className="text-zinc-200">country</code> — ISO code &amp; English name</li>
                        <li><code className="text-zinc-200">city</code> — English name</li>
                        <li><code className="text-zinc-200">asn</code> — AS number, organization/provider, AS domain</li>
                        <li><code className="text-zinc-200">proxy</code> — <code className="text-zinc-200">is_proxy</code>, <code className="text-zinc-200">is_vpn</code>, <code className="text-zinc-200">is_tor</code>, <code className="text-zinc-200">is_hosting</code>, <code className="text-zinc-200">is_cdn</code>, <code className="text-zinc-200">is_school</code>, <code className="text-zinc-200">is_anonymous</code></li>
                      </ul>
                    </div>

                    <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2">
                      <h3 className="font-semibold text-white">Conditional Daily Updates (ETag &amp; SHA-256)</h3>
                      <p className="text-zinc-400">
                        Configure the download URL in <span className="text-white">Settings → GeoIP database source</span> (<code className="text-zinc-200">geoip_mmdb_url</code>). Every 24 hours Mendako avoids re-downloading unchanged databases by checking:
                      </p>
                      <ol className="list-decimal space-y-1 pl-4 text-[11px] text-zinc-400">
                        <li><code className="text-zinc-200">{'{url}'}.sha256</code> sidecar published alongside the release.</li>
                        <li>HTTP <code className="text-zinc-200">If-None-Match</code> (<code className="text-zinc-200">ETag</code>) and <code className="text-zinc-200">If-Modified-Since</code> (<code className="text-zinc-200">304 Not Modified</code>).</li>
                        <li>If updated, writes to a versioned file so active Windows memory-mapped readers never block, then swaps atomically via <code className="text-zinc-200">Interlocked.Exchange</code>.</li>
                      </ol>
                    </div>
                  </div>

                  <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">Separate Spamhaus DROP Store (IPv4 + IPv6)</h3>
                    <p className="text-zinc-400">
                      <code className="text-zinc-200">SpamhausDropStore</code> runs independently from the GeoIP MMDB so tiny (~1,500 CIDR) hijack/abuse lists refresh every 12 hours from <code className="text-zinc-200">drop_v4.json</code> and <code className="text-zinc-200">drop_v6.json</code> into sorted binary-searched IPv4/IPv6 arrays. Toggle <code className="text-emerald-300">Use Spamhaus DROP</code> directly on any <span className="text-white">IP / GeoIP / ASN / Spamhaus Filter</span> node or click <code className="text-amber-300">Update Spamhaus</code> on the card.
                    </p>
                    <p className="text-zinc-400">
                      The log inspection endpoint (<code className="text-zinc-200">GET /api/ip-lookup</code>) reads from the same local MMDB and Spamhaus store first (<code className="text-zinc-200">source: local-mmdb</code> / <code className="text-zinc-200">local-mmdb+spamhaus</code>), falling back to <code className="text-zinc-200">ipapi.is</code> only while the local MMDB is still downloading.
                    </p>
                  </div>

                  <CodeBlock
                    title="Default Slim MMDB URL (Settings -> GeoIP database source)"
                    language="text"
                    code={`https://github.com/perdub/Merged-IP-Data/releases/latest/download/Merged-IP.mmdb`}
                  />

                  <CodeBlock
                    title="Filter Examples on IP / GeoIP / ASN / Spamhaus Filter"
                    language="text"
                    code={`# Block known hijacked/botnet client IPs before resolution:
Target Mode: ClientIp
Use Spamhaus DROP: true
Match -> Block / Static Response (Refused)

# Route Cloudflare or German hosting answers through a separate branch:
Target Mode: AnswerIps
Countries (ISO): DE, NL
Providers / Org: Cloudflare, Hetzner
ASNs: AS13335, AS24940
Match -> HTTPS / SNI Proxy Target`}
                  />
                </section>
              )}

              {activeChapter === 'operations' && (
                <section className="space-y-5">
                  <header className="border-b border-[#2b2b2b] pb-3">
                    <h1 className="text-lg font-semibold text-white">
                      11. Caching, Live Controls &amp; Logs
                    </h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      How the two-tier DNS cache works, how live node buttons operate without restarting the pipeline, and how DNS/SNI logs &amp; settings sync behave.
                    </p>
                  </header>

                  <div className="space-y-3 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">Two-Tier DNS Cache Architecture</h3>
                    <ol className="list-decimal space-y-1.5 pl-4 text-zinc-400">
                      <li><span className="text-zinc-200">L1 struct dictionary:</span> stores pre-serialized wire responses keyed by normalized QNAME + QTYPE + flags so hot cache hits allocate nearly nothing.</li>
                      <li><span className="text-zinc-200">FusionCache L2:</span> provides stampede protection (single-flight upstream fetch), <span className="text-zinc-200">Optimistic Fail-Safe</span> (serve stale answers instantly when upstream is slow or down), and <span className="text-zinc-200">Eager Refresh</span> (default 85% of TTL).</li>
                      <li><span className="text-zinc-200">Proactive hot-domain refresh:</span> tracks the top <code className="text-zinc-200">Hot Refresh Max Keys</code> domains exceeding <code className="text-zinc-200">Hot Threshold (Hits)</code> and refreshes them in the background before expiry.</li>
                      <li><span className="text-zinc-200">Live inspection:</span> the canvas card shows read-only <code className="text-sky-300">L1 Entries</code> and <code className="text-sky-300">Hot Keys</code> alongside a <code className="text-amber-300">Clear Cache</code> button calling <code className="text-zinc-200">POST /api/pipeline/action</code>.</li>
                    </ol>
                  </div>

                  <div className="grid grid-cols-1 gap-3 md:grid-cols-2 text-xs leading-relaxed text-zinc-300">
                    <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2">
                      <h3 className="font-semibold text-white">Logs &amp; IP Intel</h3>
                      <ul className="list-disc space-y-1 pl-4 text-[11px] text-zinc-400">
                        <li><span className="text-zinc-200">DNS Query Log:</span> newest entries at the top, searchable by client/domain/type, with 1-click Censys links and inline local MMDB/Spamhaus details.</li>
                        <li><span className="text-zinc-200">SNI Connections Log:</span> IPv4-mapped IPv6 addresses like <code className="text-zinc-200">[::ffff:35.210.240.68]:1344</code> normalize cleanly to <code className="text-zinc-200">35.210.240.68:1344</code>. Click any row to inspect the client IP (internal loopback targets like <code className="text-zinc-200">127.0.0.1</code> are hidden when a client IP is present).</li>
                        <li><span className="text-zinc-200">System Logs:</span> streamed over WebSocket (<code className="text-zinc-200">/api/logs/ws</code>) with inline IP links normalized to IPv4.</li>
                      </ul>
                    </div>

                    <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2">
                      <h3 className="font-semibold text-white">Frontend Settings Sync (front_settings)</h3>
                      <p className="text-[11px] text-zinc-400">
                        Visual theme, edge style/color, pipeline viewport, node orientations, and log preferences are cached in <code className="text-zinc-200">localStorage</code> for instant zero-flicker startup and synced to SQLite under a single JSON key <code className="text-zinc-200">front_settings</code> with a 450 ms debounce so your UI layout follows you across browsers.
                      </p>
                      <p className="text-[11px] text-zinc-400">
                        Note: <code className="text-zinc-200">Live</code> inline toggles on nodes only push live (<code className="text-zinc-200">POST /api/pipeline/live-property</code>) when there are no unsaved structural graph edits.
                      </p>
                    </div>
                  </div>
                </section>
              )}

              {activeChapter === 'scenarios' && (
                <section className="space-y-5">
                  <header className="border-b border-[#2b2b2b] pb-3">
                    <h1 className="text-lg font-semibold text-white">
                      12. End-to-End Scenarios
                    </h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      Four complete pipeline blueprints you can copy directly into Mendako.
                    </p>
                  </header>

                  <div className="space-y-3">
                    <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2 text-xs">
                      <h3 className="font-semibold text-white">Scenario A — Private Family DoH/DoT/DoQ Resolver with Ad-Blocking</h3>
                      <p className="font-mono text-[11px] text-emerald-300">
                        DNS Entry → Identify Client → Check Client (AnyActiveClient)
                      </p>
                      <ul className="list-disc space-y-1 pl-4 text-[11px] text-zinc-400">
                        <li><code className="text-zinc-200">Fallback</code> → Block / Static Response (<code className="text-zinc-200">Mode = Refused</code>) so strangers cannot abuse your server.</li>
                        <li><code className="text-zinc-200">On Match</code> → Route by Domain List (<code className="text-zinc-200">allowlist</code>) → On Match goes straight to <code className="text-zinc-200">DNS Cache</code>.</li>
                        <li><code className="text-zinc-200">Fallback</code> → Route by Domain List (<code className="text-zinc-200">ads-blocklist</code>, which can also contain <code className="text-zinc-200">!@list:allowlist</code> or <code className="text-zinc-200">!https://...</code>) → On Match returns <code className="text-zinc-200">NxDomain</code> or <code className="text-zinc-200">NullIp</code>.</li>
                        <li><code className="text-zinc-200">Fallback</code> → <code className="text-zinc-200">DNS Cache (FusionCache)</code> → <code className="text-zinc-200">Multi Upstream Resolver</code> (<code className="text-zinc-200">tls://1.1.1.1:853#one.one.one.one</code>).</li>
                      </ul>
                    </div>

                    <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2 text-xs">
                      <h3 className="font-semibold text-white">Scenario B — Hardened Public Authoritative DNS Server</h3>
                      <p className="font-mono text-[11px] text-emerald-300">
                        DNS Entry → Rate Limiter (SlipToTcp) → Anti-Amplification (100 B) → Authoritative DNS (Zones)
                      </p>
                      <ul className="list-disc space-y-1 pl-4 text-[11px] text-zinc-400">
                        <li>Use <code className="text-zinc-200">InterfaceA</code> / <code className="text-zinc-200">InterfaceAAAA</code> (<code className="text-zinc-200">auto</code>) so records follow VPS IP changes automatically.</li>
                        <li>UTF-8 multi-chunk <code className="text-zinc-200">TXT</code> records (over 255 bytes) split into valid RFC chunks automatically.</li>
                        <li>Wire <code className="text-zinc-200">Fallback</code> to <code className="text-zinc-200">Block / Static Response (Refused)</code> if this node should be strictly authoritative-only.</li>
                        <li>Zone transfers (<code className="text-zinc-200">AXFR</code> / <code className="text-zinc-200">IXFR</code>) are never served.</li>
                      </ul>
                    </div>

                    <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2 text-xs">
                      <h3 className="font-semibold text-white">Scenario C — Spamhaus Protection + Geo-Aware Answer Routing</h3>
                      <p className="font-mono text-[11px] text-emerald-300">
                        DNS Entry → IP/GeoIP/ASN/Spamhaus Filter (ClientIp, Spamhaus DROP = true) → Authoritative → Cache → Upstream
                      </p>
                      <ul className="list-disc space-y-1 pl-4 text-[11px] text-zinc-400">
                        <li>On the ingress check, route <code className="text-zinc-200">Match</code> (Spamhaus DROP hit) → <code className="text-zinc-200">Block / Static Response (Refused)</code>.</li>
                        <li>After <code className="text-zinc-200">DNS Cache</code> (so <code className="text-zinc-200">AnswerRecords</code> exist), place a second <code className="text-zinc-200">IP/GeoIP/ASN</code> node with <code className="text-zinc-200">Target Mode = AnswerIps</code> to match hosting providers, ASNs, or countries and branch to <code className="text-zinc-200">HTTPS / SNI Proxy Target</code>.</li>
                      </ul>
                    </div>

                    <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2 text-xs">
                      <h3 className="font-semibold text-white">Scenario D — SNI Proxy + Per-Client Dynamic List Tagging (.force / .enablesni)</h3>
                      <p className="font-mono text-[11px] text-emerald-300">
                        DNS Entry → Identify Client → DynamicListTagScript (IListManager) → Route by Domain List (sni-enabled) → HTTPS / SNI Proxy Target
                      </p>
                      <ul className="list-disc space-y-1 pl-4 text-[11px] text-zinc-400">
                        <li>Querying <code className="text-zinc-200">example.com.enablesni</code> from a client invokes <code className="text-zinc-200">ListManager.GetList("sni-enabled").AddAsync("example.com")</code> (see Chapter 9).</li>
                        <li>Wait ~1.2 s for the debounced atomic <code className="text-zinc-200">FlatDomainTrie</code> swap; subsequent lookups automatically route through <code className="text-zinc-200">mendako_ingress</code>.</li>
                        <li>Pair with a <code className="text-zinc-200">Manual Switch</code> node to bypass SNI proxying temporarily without editing wires.</li>
                      </ul>
                    </div>
                  </div>
                </section>
              )}

              {activeChapter === 'troubleshooting' && (
                <section className="space-y-5">
                  <header className="border-b border-[#2b2b2b] pb-3">
                    <h1 className="text-lg font-semibold text-white">
                      13. Troubleshooting &amp; Security Checklist
                    </h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      Quick diagnostic commands and common pitfalls when deploying Mendako publicly.
                    </p>
                  </header>

                  <CodeBlock
                    title="Verify DoH JSON & Wire Queries"
                    language="bash"
                    code={`# Test DoH JSON API (application/dns-json):
curl -sS -H 'accept: application/dns-json' "https://${effectiveEnv.domain}/dns-query?name=cloudflare.com&type=A"

# Test per-client DoH token path:
curl -sS -H 'accept: application/dns-json' "https://${effectiveEnv.domain}/${effectiveEnv.clientToken}/dns-query?name=cloudflare.com&type=A"

# Test authoritative record (+norecurse checks 'aa' flag):
dig @${effectiveEnv.ipv4} ${effectiveEnv.domain} TXT +norecurse

# Verify AXFR returns empty NODATA (zone transfer disabled):
dig @${effectiveEnv.ipv4} ${effectiveEnv.domain} AXFR`}
                  />

                  <div className="space-y-2.5 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300">
                    <h3 className="font-semibold text-white">Common Pitfalls</h3>
                    <ul className="list-disc space-y-1.5 pl-4 text-[11px] text-zinc-400">
                      <li><span className="text-zinc-200">ERR_CERT_COMMON_NAME_INVALID on raw IP:</span> browsers reject a domain cert (e.g. <code className="text-zinc-200">{effectiveEnv.domain}</code>) when accessed via <code className="text-zinc-200">https://{effectiveEnv.ipv4}</code>. Issue a separate IP cert via ACME (or access the admin UI via your domain name).</li>
                      <li><span className="text-zinc-200">Dual-stack listening:</span> keep DNS/HTTP listeners bound to <code className="text-zinc-200">[::]</code> so both IPv4 and IPv6 clients reach the server. Verify IPv6 firewall rules if curl fails on <code className="text-zinc-200">[{effectiveEnv.ipv6}]:443</code> with connection refused.</li>
                      <li><span className="text-zinc-200">Cache placement:</span> never put <code className="text-zinc-200">DNS Cache</code> before <code className="text-zinc-200">Identify Client</code>, <code className="text-zinc-200">Check Client</code>, or <code className="text-zinc-200">Route by Domain List</code>; otherwise blocked domains or unauthorized clients can be served cached answers.</li>
                      <li><span className="text-zinc-200">jsDelivr 150 MB blocklist error:</span> large repos like <code className="text-zinc-200">hagezi/dns-blocklists</code> exceed jsDelivr&apos;s limit. Always use <code className="text-zinc-200">raw.githubusercontent.com</code> URLs (without trailing colons).</li>
                      <li><span className="text-zinc-200">GeoIP shows &quot;Downloading...&quot;:</span> first boot fetches <code className="text-zinc-200">Merged-IP.mmdb</code> (~56 MiB) in the background. DNS keeps running immediately and IP Lookup temporarily falls back to <code className="text-zinc-200">ipapi.is</code> until the file opens.</li>
                    </ul>
                  </div>
                </section>
              )}

              {activeChapter === 'script-api' && (
                <section className="space-y-5">
                  <header className="border-b border-[#2b2b2b] pb-3">
                    <h1 className="text-lg font-semibold text-white">
                      14. Script API, Attributes &amp; ARSoft Reference
                    </h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      Complete reference for built-in helpers inherited from <code className="text-zinc-200">Script</code> / <code className="text-zinc-200">DnsScript</code>, UI/runtime attributes, and <code className="text-zinc-200">ARSoft.Tools.Net.Dns</code> types.
                    </p>
                  </header>

                  <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2.5 text-xs">
                    <h3 className="font-semibold text-white">Built-in Script APIs (on <code className="text-zinc-200">Script</code> / <code className="text-zinc-200">DnsScript</code>)</h3>
                    <div className="overflow-x-auto rounded border border-[#262626] bg-[#141414]">
                      <table className="w-full text-left text-[11px]">
                        <thead className="border-b border-[#262626] bg-[#1b1b1b] text-zinc-400">
                          <tr>
                            <th className="px-2.5 py-1.5 font-medium">Member</th>
                            <th className="px-2.5 py-1.5 font-medium">Type</th>
                            <th className="px-2.5 py-1.5 font-medium">Purpose</th>
                          </tr>
                        </thead>
                        <tbody className="divide-y divide-[#222] text-zinc-300">
                          <tr>
                            <td className="px-2.5 py-1.5 font-mono text-emerald-300">GetHttpClient(name?)</td>
                            <td className="px-2.5 py-1.5 font-mono text-zinc-400">HttpClient</td>
                            <td className="px-2.5 py-1.5 text-zinc-400">Pooled <code className="text-zinc-200">HttpClient</code> backed by <code className="text-zinc-200">IHttpClientFactory</code> (2 min lifetime rotation, avoids socket exhaustion).</td>
                          </tr>
                          <tr>
                            <td className="px-2.5 py-1.5 font-mono text-sky-300">ListManager</td>
                            <td className="px-2.5 py-1.5 font-mono text-zinc-400">IListManager?</td>
                            <td className="px-2.5 py-1.5 text-zinc-400">Access virtual domain lists: <code className="text-zinc-200">GetListNames()</code> and <code className="text-zinc-200">GetList(nameOrId)</code> returning <code className="text-zinc-200">IMendakoList?</code> (<code className="text-zinc-200">GetEntries()</code>, <code className="text-zinc-200">AddAsync(line)</code>, <code className="text-zinc-200">RemoveAsync(line)</code>, <code className="text-zinc-200">ReplaceAllAsync(entries)</code>). Saves to SQLite + atomic trie rebuild.</td>
                          </tr>
                          <tr>
                            <td className="px-2.5 py-1.5 font-mono text-cyan-300">IpLists</td>
                            <td className="px-2.5 py-1.5 font-mono text-zinc-400">IIpListManager?</td>
                            <td className="px-2.5 py-1.5 text-zinc-400">Fast IPv4/IPv6 virtual IP list lookups (single IPs, CIDRs, ranges, <code className="text-zinc-200">@List</code> includes, <code className="text-zinc-200">!</code> excludes): <code className="text-zinc-200">IsMatch(nameOrId, ip)</code>, <code className="text-zinc-200">GetListNames()</code>, and <code className="text-zinc-200">GetList(nameOrId)</code> returning <code className="text-zinc-200">IMendakoIpList?</code> (<code className="text-zinc-200">Contains(IPAddress/string)</code>, <code className="text-zinc-200">RangeCount</code>, <code className="text-zinc-200">GetEntries()</code>, <code className="text-zinc-200">AddAsync</code>, <code className="text-zinc-200">RemoveAsync</code>, <code className="text-zinc-200">ReplaceAllAsync</code>).</td>
                          </tr>
                          <tr>
                            <td className="px-2.5 py-1.5 font-mono text-emerald-300">ScheduledScript</td>
                            <td className="px-2.5 py-1.5 font-mono text-zinc-400">abstract class</td>
                            <td className="px-2.5 py-1.5 text-zinc-400">Separate base class for cron-scheduled background jobs (configured under <strong className="text-zinc-200">Scheduled Jobs</strong>). Override <code className="text-zinc-200">Task ExecuteAsync(CancellationToken ct)</code> — automatically receives <code className="text-zinc-200">GetHttpClient()</code>, <code className="text-zinc-200">ListManager</code>, <code className="text-zinc-200">IpLists</code>, and <code className="text-zinc-200">IpIntel</code>.</td>
                          </tr>
                          <tr>
                            <td className="px-2.5 py-1.5 font-mono text-amber-300">IpIntel</td>
                            <td className="px-2.5 py-1.5 font-mono text-zinc-400">IIpIntelService?</td>
                            <td className="px-2.5 py-1.5 text-zinc-400">Instant local lookups against <code className="text-zinc-200">Merged-IP.mmdb</code> and Spamhaus DROP: <code className="text-zinc-200">Lookup(IPAddress)</code> returning <code className="text-zinc-200">IpIntelInfo?</code> (CountryIso, CountryName, CityName, Asn, AsOrg, AsDomain, IsProxy, IsVpn, IsTor, IsHosting, IsCdn, IsSchool, IsAnonymous, IsSpamhausListed, PrefixLength) and <code className="text-zinc-200">IsSpamhausListed(IPAddress)</code>.</td>
                          </tr>
                          <tr>
                            <td className="px-2.5 py-1.5 font-mono text-violet-300">GetPlugins&lt;T&gt;()</td>
                            <td className="px-2.5 py-1.5 font-mono text-zinc-400">IReadOnlyList&lt;T&gt;</td>
                            <td className="px-2.5 py-1.5 text-zinc-400">Query sibling node instances in the same active pipeline graph (e.g., <code className="text-zinc-200">GetPlugins&lt;DnsInterfaceIpSelector&gt;()</code>).</td>
                          </tr>
                        </tbody>
                      </table>
                    </div>
                  </div>

                  <CodeBlock
                    title="Example: Using IpIntel (IIpIntelService) inside a C# script"
                    language="csharp"
                    code={`[ScriptNode(
    Name = "Block Spamhaus / Foreign Clients",
    Category = "Security",
    Description = "Uses inherited IpIntel (local MMDB + Spamhaus DROP) with zero external API calls.")]
public sealed class GeoGuardScript : DnsScript
{
    public override ValueTask Process(DnsContext ctx, CancellationToken ct = default)
    {
        var ip = ctx.RemoteEndpoint?.Address;
        if (ip is not null && IpIntel is not null)
        {
            var info = IpIntel.Lookup(ip);
            if (info is { IsSpamhausListed: true } or { IsTor: true })
            {
                ctx.Response = ctx.CreateResponse(ReturnCode.Refused);
                return ValueTask.CompletedTask;
            }
        }

        return Next is not null ? Next.Process(ctx, ct) : ValueTask.CompletedTask;
    }
}`}
                  />

                  <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-3 text-xs">
                    <h3 className="font-semibold text-white">Attributes Reference</h3>

                    <div>
                      <div className="font-mono text-[11px] font-semibold text-emerald-300">[ScriptNode] (class attribute)</div>
                      <ul className="mt-1 list-disc space-y-0.5 pl-4 text-[11px] text-zinc-400">
                        <li><code className="text-zinc-200">Name</code> — display title in the node palette and canvas card.</li>
                        <li><code className="text-zinc-200">Category</code> — palette submenu folder (<code className="text-zinc-200">Core</code>, <code className="text-zinc-200">Clients</code>, <code className="text-zinc-200">Security</code>, <code className="text-zinc-200">Filters</code>, <code className="text-zinc-200">Routing</code>, <code className="text-zinc-200">Resolvers</code>, <code className="text-zinc-200">Responses</code>).</li>
                        <li><code className="text-zinc-200">Description</code> — full-text searchable description shown in the add-node picker.</li>
                      </ul>
                    </div>

                    <div>
                      <div className="font-mono text-[11px] font-semibold text-sky-300">[Property] (property attribute)</div>
                      <ul className="mt-1 list-disc space-y-0.5 pl-4 text-[11px] text-zinc-400">
                        <li><code className="text-zinc-200">Name</code> — label displayed in the inspector and on the node card.</li>
                        <li><code className="text-zinc-200">Description</code> — tooltip/helper text under the field.</li>
                        <li><code className="text-zinc-200">ReadOnly</code> — prevents editing; great for live runtime counters (e.g., <code className="text-zinc-200">L1Entries</code>, <code className="text-zinc-200">SpamhausPrefixes</code>).</li>
                        <li><code className="text-zinc-200">Hidden</code> — hides the property or inherited link port (e.g., hiding <code className="text-zinc-200">Next</code> on <code className="text-zinc-200">DnsMultiUpstream</code> and <code className="text-zinc-200">DnsAuthoritativeServer</code>).</li>
                        <li><code className="text-zinc-200">OptionSource</code> — binds a string dropdown dynamically (e.g., <code className="text-zinc-200">&quot;DomainLists&quot;</code>, <code className="text-zinc-200">&quot;Clients&quot;</code>).</li>
                        <li><code className="text-zinc-200">ShowOnNode</code> — renders the field directly on the canvas card (inline toggle/buttons/dropdown for editable <code className="text-zinc-200">bool</code>/<code className="text-zinc-200">enum</code>, or a stat row when <code className="text-zinc-200">ReadOnly = true</code>).</li>
                        <li><code className="text-zinc-200">Live</code> — pushes changes immediately to the running node via <code className="text-zinc-200">POST /api/pipeline/live-property</code> without restarting the graph (snapshot is debounced into a new version).</li>
                      </ul>
                    </div>

                    <div>
                      <div className="font-mono text-[11px] font-semibold text-amber-300">[NodeAction] (method attribute)</div>
                      <ul className="mt-1 list-disc space-y-0.5 pl-4 text-[11px] text-zinc-400">
                        <li><code className="text-zinc-200">Label</code> — button text rendered directly on the canvas card (calls <code className="text-zinc-200">POST /api/pipeline/action</code>).</li>
                        <li><code className="text-zinc-200">Description</code> — tooltip shown on hover.</li>
                        <li><code className="text-zinc-200">Confirm</code> — prompts for confirmation before invoking (default <code className="text-zinc-200">false</code>).</li>
                        <li>Supported signatures: <code className="text-zinc-200">void Foo()</code>, <code className="text-zinc-200">Task Foo()</code>, <code className="text-zinc-200">ValueTask Foo()</code>, with an optional <code className="text-zinc-200">CancellationToken</code> parameter.</li>
                      </ul>
                    </div>
                  </div>

                  <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 space-y-2 text-xs text-zinc-300">
                    <h3 className="font-semibold text-white">External Docs (ARSoft.Tools.Net.Dns)</h3>
                    <p className="text-[11px] text-zinc-400">
                      <code className="text-zinc-200">ctx.Request</code> and <code className="text-zinc-200">ctx.Response</code> are instances of <code className="text-zinc-200">ARSoft.Tools.Net.Dns.DnsMessage</code>:
                    </p>
                    <ul className="list-disc space-y-1 pl-4 text-[11px]">
                      <li>
                        <a href="https://docs.ar-soft.de/arsoft.tools.net/index.html" target="_blank" rel="noopener noreferrer" className="text-[var(--accent)] hover:underline">
                          ARSoft.Tools.Net Official API Documentation
                        </a>
                      </li>
                      <li>
                        <a href="https://docs.ar-soft.de/arsoft.tools.net/html/T_ARSoft_Tools_Net_Dns_DnsMessage.htm" target="_blank" rel="noopener noreferrer" className="text-[var(--accent)] hover:underline">
                          DnsMessage Class (Questions, AnswerRecords, AuthorityRecords, AdditionalRecords, ReturnCode)
                        </a>
                      </li>
                      <li>
                        <a href="https://docs.ar-soft.de/arsoft.tools.net/html/T_ARSoft_Tools_Net_Dns_RecordType.htm" target="_blank" rel="noopener noreferrer" className="text-[var(--accent)] hover:underline">
                          RecordType Enum (A, Aaaa, CName, Txt, Mx, Ns, Https, Any, ...)
                        </a>
                      </li>
                      <li>
                        <a href="https://docs.ar-soft.de/arsoft.tools.net/html/T_ARSoft_Tools_Net_Dns_ReturnCode.htm" target="_blank" rel="noopener noreferrer" className="text-[var(--accent)] hover:underline">
                          ReturnCode Enum (NoError, NxDomain, Refused, ServerFailure, ...)
                        </a>
                      </li>
                    </ul>
                  </div>
                </section>
              )}

              {activeChapter === 'service-addresses' && (
                <section className="space-y-5">
                  <div>
                    <h2 className="text-lg font-semibold text-white">15. Service Addresses, Mirror Hosts &amp; ECH Proxy</h2>
                    <p className="mt-1 text-xs text-zinc-400">
                      Complete reference for dynamic <code className="text-zinc-200">*.address.&lt;zone&gt;</code> DNS reflection records, isolated mirror domains, RAM-served JS injection assets, and end-to-end <code className="text-zinc-200">rama</code> BoringSSL MITM / ECH proxy setup.
                    </p>
                  </div>

                  {/* 1. Dynamic Reflection Records */}
                  <div className="space-y-3 rounded border border-[#2d2d2d] bg-[#1a1a1a] p-4">
                    <h3 className="text-sm font-semibold text-white">1. Dynamic Reflection Records (<code className="text-[var(--accent)]">*.address.{effectiveEnv.domain}</code>)</h3>
                    <p className="text-xs text-zinc-300">
                      Any authoritative zone served by <code className="text-zinc-200">AuthoritativeDnsStore</code> automatically synthesizes <code className="text-zinc-200">A</code> and <code className="text-zinc-200">AAAA</code> answers for hostnames ending with <code className="text-zinc-200">.address.{effectiveEnv.domain}</code>. This is useful for local/staging apps, callbacks, OAuth testing, and pointing mirror/proxy tests at arbitrary IP addresses without creating static DNS records.
                    </p>
                    <div className="overflow-x-auto rounded border border-[#2a2a2a]">
                      <table className="w-full text-left text-xs">
                        <thead className="border-b border-[#2a2a2a] bg-[#141414] text-zinc-400">
                          <tr>
                            <th className="px-3 py-2 font-medium">Format</th>
                            <th className="px-3 py-2 font-medium">Example Query</th>
                            <th className="px-3 py-2 font-medium">DNS Answer</th>
                          </tr>
                        </thead>
                        <tbody className="divide-y divide-[#252525] text-zinc-300">
                          <tr>
                            <td className="px-3 py-2 font-medium text-white">Dotted IPv4</td>
                            <td className="px-3 py-2 font-mono text-[11px]">1.2.3.4.address.{effectiveEnv.domain}</td>
                            <td className="px-3 py-2 font-mono text-[11px] text-emerald-400">A 1.2.3.4</td>
                          </tr>
                          <tr>
                            <td className="px-3 py-2 font-medium text-white">Subdomain + Dotted IPv4</td>
                            <td className="px-3 py-2 font-mono text-[11px]">app.1.2.3.4.address.{effectiveEnv.domain}</td>
                            <td className="px-3 py-2 font-mono text-[11px] text-emerald-400">A 1.2.3.4</td>
                          </tr>
                          <tr>
                            <td className="px-3 py-2 font-medium text-white">Dashed IPv4 (single label)</td>
                            <td className="px-3 py-2 font-mono text-[11px]">1-2-3-4.address.{effectiveEnv.domain}</td>
                            <td className="px-3 py-2 font-mono text-[11px] text-emerald-400">A 1.2.3.4</td>
                          </tr>
                          <tr>
                            <td className="px-3 py-2 font-medium text-white">Dashed IPv6 (<code className="text-zinc-200">--</code> → <code className="text-zinc-200">::</code>)</td>
                            <td className="px-3 py-2 font-mono text-[11px]">2001-db8--1.address.{effectiveEnv.domain}</td>
                            <td className="px-3 py-2 font-mono text-[11px] text-sky-400">AAAA 2001:db8::1</td>
                          </tr>
                        </tbody>
                      </table>
                    </div>
                    <p className="text-[11px] text-zinc-400">
                      Dashed IPv4 strictly requires 4 decimal octets (<code className="text-zinc-200">0..255</code>); shorthand forms like <code className="text-zinc-200">1-2.address.{effectiveEnv.domain}</code> are rejected.
                    </p>
                  </div>

                  {/* 2. Mirror Hostnames */}
                  <div className="space-y-3 rounded border border-[#2d2d2d] bg-[#1a1a1a] p-4">
                    <h3 className="text-sm font-semibold text-white">2. Mirror Proxy Hostnames &amp; Profile Isolation</h3>
                    <p className="text-xs text-zinc-300">
                      When <code className="text-zinc-200">mirror_domain_suffix</code> is configured (e.g. <code className="text-zinc-200">{effectiveEnv.domain}</code>), <code className="text-zinc-200">mendako_ingress</code> supports isolated multi-profile browser mirroring under a single wildcard TLS certificate (<code className="text-zinc-200">*.{effectiveEnv.domain}</code>).
                    </p>
                    <ul className="list-disc space-y-1.5 pl-4 text-xs text-zinc-300">
                      <li>
                        <strong className="text-white">Shortcut URL</strong> (redirects with <code className="text-zinc-200">301</code> to the canonical single-label host): <code className="text-zinc-200">x.com.main.mirror.{effectiveEnv.domain}</code> or <code className="text-zinc-200">x.com.mirror.{effectiveEnv.domain}</code> (default profile: <code className="text-zinc-200">default</code>).
                      </li>
                      <li>
                        <strong className="text-white">Canonical single-label host</strong>: <code className="text-zinc-200">x-com--main.{effectiveEnv.domain}</code> (matches <code className="text-zinc-200">*.{effectiveEnv.domain}</code> TLS certificates without multi-level wildcard issues).
                      </li>
                      <li>
                        <strong className="text-white">Hyphenated domains</strong>: literal hyphens (<code className="text-zinc-200">-</code>) are escaped as triple hyphens (<code className="text-zinc-200">---</code>), so <code className="text-zinc-200">my-site.com</code> encodes reversibly to <code className="text-zinc-200">my---site-com--main.{effectiveEnv.domain}</code>.
                      </li>
                      <li>
                        <strong className="text-white">Isolation guarantees</strong>: <code className="text-zinc-200">Domain=</code> is stripped from <code className="text-zinc-200">Set-Cookie</code>, upstream <code className="text-zinc-200">Location</code> redirects are rewritten to the canonical mirror host, and HTML/JSON links are rewritten case-insensitively with host-boundary checks (so <code className="text-zinc-200">x.com.evil.com</code> is untouched).
                      </li>
                    </ul>
                  </div>

                  {/* 3. Internal JS Assets */}
                  <div className="space-y-3 rounded border border-[#2d2d2d] bg-[#1a1a1a] p-4">
                    <h3 className="text-sm font-semibold text-white">3. Internal JS Injection Assets</h3>
                    <p className="text-xs text-zinc-300">
                      JS assets uploaded for MITM proxy rules are stored in RAM and served directly from same-origin paths:
                    </p>
                    <p className="rounded bg-[#141414] px-3 py-2 font-mono text-[11px] text-emerald-300">
                      /__mendako/js/&lt;slug&gt;.js
                    </p>
                    <p className="text-xs text-zinc-400">
                      Slugs are sanitized to <code className="text-zinc-200">[a-z0-9_-]</code> (lowercase). HTML injection supports <code className="text-zinc-200">head_start</code>, <code className="text-zinc-200">head_end</code>, <code className="text-zinc-200">body_start</code>, and <code className="text-zinc-200">body_end</code>. Responses exceeding the 8 MiB MITM rewrite limit return <code className="text-zinc-200">502 Bad Gateway</code> with framing headers cleared rather than silently truncating.
                    </p>
                  </div>

                  {/* 4. Proxy & MITM Setup */}
                  <div className="space-y-3 rounded border border-[#2d2d2d] bg-[#1a1a1a] p-4">
                    <h3 className="text-sm font-semibold text-white">4. Configuring SNI Proxy, MITM &amp; ECH (<code className="text-[var(--accent)]">rama</code> BoringSSL)</h3>
                    <ol className="list-decimal space-y-2 pl-4 text-xs text-zinc-300">
                      <li>
                        <strong className="text-white">Enable Ingress &amp; Listeners</strong>: Go to <em>Ingress</em>, enable the native <code className="text-zinc-200">mendako_ingress</code> engine, and confirm TCP/UDP <code className="text-zinc-200">:443</code> (plus optional alt-ports).
                      </li>
                      <li>
                        <strong className="text-white">Choose Route Mode</strong>:
                        <ul className="mt-1 list-disc space-y-1 pl-4 text-zinc-400">
                          <li><code className="text-zinc-200">Direct</code> / <code className="text-zinc-200">Upstream</code> — L4 SNI/QUIC passthrough without terminating TLS.</li>
                          <li><code className="text-zinc-200">Socks5</code> — chains upstream connections through a configured SOCKS5 proxy.</li>
                          <li><code className="text-zinc-200">Terminate</code> — full TLS / HTTP/3 MITM using an Intermediate CA loaded into RAM (supports proxy rules, JS injection, Roto JIT scripts, and Mirror rewriting).</li>
                          <li><code className="text-zinc-200">DynamicOrigin</code> — resolves SNI dynamically with SSRF protection (blocks loopback, private, and configured blocked origin IPs).</li>
                        </ul>
                      </li>
                      <li>
                        <strong className="text-white">Load Intermediate CA (for MITM)</strong>: Upload your Intermediate CA certificate + private key PEM in Ingress settings (held in RAM only), and install the Root CA on trusted client devices. Leaf certificates are issued on the fly and cached in memory.
                      </li>
                      <li>
                        <strong className="text-white">Enable ECH (Encrypted Client Hello)</strong>:
                        <ul className="mt-1 list-disc space-y-1 pl-4 text-zinc-400">
                          <li>Generate an ECH keypair with your cover <code className="text-zinc-200">public_name</code> (e.g. <code className="text-zinc-200">cover.{effectiveEnv.domain}</code>) and <code className="text-zinc-200">config_id</code>.</li>
                          <li>Key rotation is zero-downtime: keep the previous key active so in-flight clients still decrypt while DNS advertises only the current <code className="text-zinc-200">ech=&lt;base64&gt;</code> config list.</li>
                          <li>In the DNS Pipeline, enable the <em>HTTPS / SNI Proxy Target</em> node so Type 65 <code className="text-zinc-200">HTTPS</code> records advertise your <code className="text-zinc-200">ech=</code> parameter and optional alt-port.</li>
                          <li>Outer ECH grease for non-public names passes straight to Kestrel; real outer ECH matching <code className="text-zinc-200">public_name</code> is decrypted by BoringSSL and routed using the inner SNI (including <code className="text-zinc-200">require_auth</code> enforcement).</li>
                        </ul>
                      </li>
                      <li>
                        <strong className="text-white">Live Connections &amp; Degradation</strong>: Active TCP, DynamicOrigin, and UDS connections appear in Live Connections with byte counters, instant kill, and validated degradation profiles (<code className="text-zinc-200">bandwidth_kbps</code>, <code className="text-zinc-200">latency_ms</code>, <code className="text-zinc-200">jitter_ms</code>, <code className="text-zinc-200">loss_pct</code> <code className="text-zinc-200">0..100</code>, <code className="text-zinc-200">max_duration_sec</code>, <code className="text-zinc-200">stall_after_bytes</code>).
                      </li>
                    </ol>
                  </div>

                  {/* 5. Verification Commands */}
                  <div className="space-y-3 rounded border border-[#2d2d2d] bg-[#1a1a1a] p-4">
                    <h3 className="text-sm font-semibold text-white">5. Quick Verification Commands</h3>
                    <CodeBlock
                      title="Verify service reflection records (A / AAAA)"
                      language="bash"
                      code={`# Dotted & dashed IPv4 reflection\ndig @${effectiveEnv.ipv4} 1.2.3.4.address.${effectiveEnv.domain} A +short\ndig @${effectiveEnv.ipv4} 1-2-3-4.address.${effectiveEnv.domain} A +short\n\n# Dashed IPv6 reflection (-- expands to ::)\ndig @${effectiveEnv.ipv4} 2001-db8--1.address.${effectiveEnv.domain} AAAA +short`}
                    />
                    <CodeBlock
                      title="Verify HTTPS RR (Type 65) and ECH / HTTP/3"
                      language="bash"
                      code={`# Inspect advertised HTTPS record & ech= config list\ndig @${effectiveEnv.ipv4} app.${effectiveEnv.domain} HTTPS +short\n\n# Test ECH handshake with curl built with --ech support\ncurl-ech --ech hard --ech "ecl:<BASE64_ECH_CONFIG_LIST>" https://app.${effectiveEnv.domain}/\n\n# Test HTTP/3 MITM with trusted Root CA\ncurl-ech --http3-only --cacert /path/to/root-ca.pem https://app.${effectiveEnv.domain}/`}
                    />
                  </div>
                </section>
              )}
            </div>
          </main>

          {/* Right search + jump sidebar for Chapter 2 (mirrors SettingsPage) */}
          {activeChapter === 'nodes' && (
            <aside className="hidden w-64 shrink-0 flex-col border-l border-[#2a2a2a] p-4 lg:flex">
              <div className="flex items-center gap-2 rounded border border-[#363636] px-2.5 py-1.5 focus-within:border-[var(--accent)]">
                <Search className="h-3.5 w-3.5 shrink-0 text-zinc-400" />
                <input
                  type="text"
                  value={nodeSearch}
                  onChange={(e) => setNodeSearch(e.target.value)}
                  placeholder="Search nodes..."
                  className="w-full bg-transparent text-xs text-white placeholder-zinc-500 focus:outline-none"
                />
              </div>

              <div className="mt-5 space-y-4 overflow-y-auto">
                {groupedNodes.map((group) => (
                  <div key={group.category}>
                    <div className="px-2 text-[11px] font-medium text-zinc-500">{group.category}</div>
                    <div className="mt-1 space-y-0.5">
                      {group.items.map((node) => {
                        const active = activeNodeName === node.fullName;
                        return (
                          <button
                            key={node.fullName}
                            type="button"
                            onClick={() => scrollToNode(node.fullName)}
                            className={`block w-full truncate border-l-2 px-2.5 py-1.5 text-left text-xs transition ${
                              active
                                ? 'border-[var(--accent)] text-white'
                                : 'border-transparent text-zinc-400 hover:border-zinc-600 hover:text-zinc-200'
                            }`}
                          >
                            {node.displayName}
                          </button>
                        );
                      })}
                    </div>
                  </div>
                ))}
              </div>
            </aside>
          )}
        </div>
      </div>
    </div>
  );
}
