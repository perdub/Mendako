import type { NodeLink, NodeProperty, PipelineNode } from '../../api/client';

export interface WikiEnvContext {
  ipv4: string;
  ipv6: string;
  ipv4Subnet: string;
  ipv6Prefix: string;
  interfaceName: string;
  domain: string;
  clientName: string;
  clientAlias: string;
  clientToken: string;
  listName: string;
}

export interface NodeDocEntry {
  fullName: string;
  displayName: string;
  category: 'Core' | 'Clients' | 'Security' | 'Filtering' | 'Routing' | 'Responses' | 'Resolvers';
  summary: string;
  outputs: string[];
  liveControls?: string[];
  actions?: string[];
  properties: { name: string; defaultVal?: string; details: string }[];
  tip: string;
}

export const NODE_CATALOG: NodeDocEntry[] = [
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsEnter',
    displayName: 'DNS Entry',
    category: 'Core',
    summary: 'Root entry point for every incoming DNS request arriving over UDP/TCP (:53), DoT (:853), DoQ (:853), or DoH (/dns-query). Holds the initial DnsContext and forwards execution directly to Next.',
    outputs: ['Next'],
    properties: [],
    tip: 'Every active DNS Pipeline starts from exactly one DNS Entry node. Place security nodes (Rate Limiter, Anti-Amplification) and Client Identification directly behind it.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsClientIdentifyNode',
    displayName: 'Identify Client (FusionCache)',
    category: 'Clients',
    summary: 'Matches incoming queries against configured Clients using DoH token path (/token/dns-query), DoT/DoQ/DoH subdomain alias (alias.dns.example.com), or source IP/CIDR. Results are cached with FusionCache and attached to DnsContext.Client.',
    outputs: ['Next', 'On Unidentified (Optional)'],
    properties: [
      { name: 'Cache TTL (Seconds)', defaultVal: '60', details: 'Duration to cache resolved client lookups inside FusionCache.' },
      { name: 'Include Disabled Clients', defaultVal: 'false', details: 'When true, disabled client profiles are still attached to DnsContext.Client so downstream nodes can branch on them explicitly.' },
    ],
    tip: 'Place early in the pipeline before Check Client or HTTPS / SNI Proxy Target so per-client routing and SNI authorization work reliably.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsClientCheckNode',
    displayName: 'Check Client',
    category: 'Clients',
    summary: 'Pure router that inspects DnsContext.Client (set by Identify Client) and sends matching queries to On Match or non-matching queries to Fallback.',
    outputs: ['On Match', 'Fallback'],
    liveControls: ['Check Mode (live inline)'],
    properties: [
      { name: 'Check Mode', defaultVal: 'AnyActiveClient', details: 'Live inline selector: AnyActiveClient | SniProxyAllowed | SpecificClientName | HasTag.' },
      { name: 'Client Name', defaultVal: '(dropdown)', details: 'Target client name used when Check Mode is SpecificClientName.' },
      { name: 'Tag / Token', defaultVal: '""', details: 'Tag or token string matched when Check Mode is HasTag.' },
    ],
    tip: 'To build a private resolver, connect Fallback to Block / Static Response (Mode = Refused).',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsAmplificationFilter',
    displayName: 'Anti-Amplification (Force TCP)',
    category: 'Security',
    summary: 'Protects UDP DNS listeners from reflection/amplification attacks. Optionally truncates high-amplification UDP ANY / DNSKEY (DO=1) queries immediately, and truncates (TC=1) any downstream UDP response larger than Max UDP Response Bytes so real clients retry over TCP.',
    outputs: ['Next'],
    liveControls: ['Force TCP On ANY / DNSKEY (live toggle)'],
    properties: [
      { name: 'Max UDP Response Bytes', defaultVal: '100', details: 'Byte threshold above which UDP replies return TC=1 (forcing TCP retry).' },
      { name: 'Force TCP On ANY / DNSKEY (DO=1)', defaultVal: 'true', details: 'Live inline toggle: immediately force TCP on ANY or DNSSEC DNSKEY UDP queries before calling Next.' },
    ],
    tip: 'Always keep this ahead of public Authoritative DNS Zones and recursive resolvers.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsRateLimitNode',
    displayName: 'Rate Limiter',
    category: 'Security',
    summary: 'Bounded-memory token-bucket rate limiter protecting against floods per Client IP, /24 or /64 subnet, domain, or client+domain pair.',
    outputs: ['Next', 'On Exceeded'],
    properties: [
      { name: 'Requests Per Window', defaultVal: '120', details: 'Maximum burst/refill tokens granted per window.' },
      { name: 'Window (Seconds)', defaultVal: '1', details: 'Token refill interval.' },
      { name: 'Scope', defaultVal: 'ClientIp', details: 'ClientIp | Subnet24Or64 | Domain | ClientAndDomain.' },
      { name: 'On Limit Action', defaultVal: 'Refuse', details: 'Refuse (REFUSED) | SlipToTcp (TC=1) | Drop (no reply) | RouteOnly (follow On Exceeded).' },
      { name: 'Ignore Loopback', defaultVal: 'true', details: 'Exempt 127.0.0.1 / ::1 from limiting for local diagnostics.' },
      { name: 'Max Tracked Clients', defaultVal: '65536', details: 'Upper cap on tracked buckets to prevent memory exhaustion during spoofed UDP floods.' },
    ],
    tip: 'For UDP abuse, SlipToTcp slows spoofed traffic without breaking legitimate TCP-capable resolvers.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsDomainListFilter',
    displayName: 'Route by Domain List',
    category: 'Routing',
    summary: 'Matches the queried domain against a shared virtual Domain List compiled into a lock-free, zero-allocation FlatDomainTrie (supports external URLs, wildcards, !exceptions, @list: includes, !@list: full-list exclusions, and !https://... full-URL exclusions).',
    outputs: ['On Match', 'Fallback'],
    properties: [
      { name: 'Domain List', defaultVal: '(dropdown)', details: 'Select any virtual Domain List managed on the Domain Lists page.' },
    ],
    tip: 'All nodes pointing to the same list share one immutable FlatDomainTrie in memory, updated atomically via Interlocked.Exchange. Chain allowlist -> blocklist or use !@list:allowlist inside the blocklist itself.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsSplitMerge',
    displayName: 'Split & Merge Branches',
    category: 'Filtering',
    summary: 'Runs multiple sub-branches (sequentially or in parallel), combines their DnsContext.Verdict flags set by Mark Verdict nodes, and routes blocked queries to On Blocked or clean queries to Next.',
    outputs: ['Branches (#1..#N)', 'On Blocked', 'Next'],
    liveControls: ['Merge Mode (live inline)'],
    properties: [
      { name: 'Execution Mode', defaultVal: 'Sequential', details: 'Sequential or Parallel branch evaluation.' },
      { name: 'Merge Mode', defaultVal: 'BlockWins', details: 'Live inline selector: BlockWins | AllowOverridesBlock | AllMustAllow.' },
    ],
    tip: 'Use AllowOverridesBlock when combining an Allowlist branch with one or more Blocklist branches.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsSetVerdict',
    displayName: 'Mark Verdict (Block / Allow)',
    category: 'Filtering',
    summary: 'Applies a verdict flag (Block, Allow, or Reset) onto DnsContext.Verdict without terminating execution, then forwards to Next. Used inside Split & Merge Branches.',
    outputs: ['Next'],
    liveControls: ['Verdict (live inline)'],
    properties: [
      { name: 'Verdict', defaultVal: 'Block', details: 'Live inline selector: Block | Allow | Reset.' },
    ],
    tip: 'Pair with Route by Domain List inside Split & Merge Branches to compose flexible multi-list rules.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsIpFilterNode',
    displayName: 'IP / GeoIP / ASN / Spamhaus Filter',
    category: 'Filtering',
    summary: 'Evaluates either Client IP or resolved A/AAAA Answer IPs against CIDR subnets, Country ISO code, English City name, ASN, Provider/Org, proxy/VPN/Tor/hosting/CDN/anonymous flags (memory-mapped slim perdub/Merged-IP-Data MMDB, updated daily via SHA-256 / ETag), and the independent Spamhaus DROP (v4+v6) feed.',
    outputs: ['Match', 'No Match'],
    liveControls: ['Target Mode (live inline)', 'Use Spamhaus DROP (live toggle)', 'GeoIP DB & Spamhaus DROP (read-only stats)'],
    actions: ['Update GeoIP DB', 'Update Spamhaus'],
    properties: [
      { name: 'Target Mode', defaultVal: 'ClientIp', details: 'Live inline selector: ClientIp | AnswerIps | ClientOrAnswer.' },
      { name: 'Use Spamhaus DROP', defaultVal: 'false', details: 'Live inline toggle: match IPs present in the auto-updating Spamhaus DROP IPv4/IPv6 lists.' },
      { name: 'CIDRs / Subnets', defaultVal: '""', details: 'Comma or newline-separated IPv4/IPv6 CIDRs (e.g. 10.0.0.0/8, 2001:db8::/32).' },
      { name: 'Countries (ISO)', defaultVal: '""', details: 'ISO 3166-1 alpha-2 codes (e.g. RU, DE, NL, US).' },
      { name: 'Cities (English)', defaultVal: '""', details: 'Case-insensitive substring match against English city names from Merged-IP.mmdb.' },
      { name: 'ASNs', defaultVal: '""', details: 'Autonomous System Numbers (e.g. AS13335, 15169).' },
      { name: 'Providers / Org', defaultVal: '""', details: 'Substring match against AS organization or AS domain (e.g. Cloudflare, Hetzner, Google).' },
      { name: 'Match Proxy / VPN / Tor / Hosting / CDN / Anonymous', defaultVal: 'false', details: 'Individual boolean flags sourced from the merged MMDB.' },
      { name: 'Custom GeoIP URL', defaultVal: '""', details: 'Optional override MMDB URL for this node; otherwise uses Settings -> GeoIP database source (default: perdub/Merged-IP-Data).' },
    ],
    tip: 'Place before Upstream when filtering ClientIp, or after Cache/Upstream when filtering resolved AnswerIps. DNS & SNI log IP Intel (/api/ip-lookup) uses the same local MMDB + Spamhaus DROP store.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsRoute',
    displayName: 'Route by Regex',
    category: 'Routing',
    summary: 'Matches the normalized queried domain against a case-insensitive C# regular expression. Matches continue to Next; all others go to Fallback.',
    outputs: ['Next', 'Fallback'],
    properties: [
      { name: 'Regex to match', defaultVal: '.*', details: 'Case-insensitive regex matched against NormalizedDomain.' },
    ],
    tip: 'Ideal for Split-DNS, e.g. (^|\\.)corp\\.internal$ -> Simple Upstream pointing at your LAN/corporate resolver.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsRecordTypeRoute',
    displayName: 'Route by Record Type',
    category: 'Routing',
    summary: 'Routes DNS queries based on question RecordType (A, AAAA, HTTPS, TXT, MX, etc.) to Next or Fallback.',
    outputs: ['Next', 'Fallback'],
    properties: [
      { name: 'Record Types', defaultVal: '["A","Aaaa"]', details: 'List of DNS record types that take the Next branch.' },
    ],
    tip: 'Use to send A, AAAA, and HTTPS (Type 65) queries through HTTPS / SNI Proxy Target while bypassing MX/TXT straight to upstream.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsSwitch',
    displayName: 'Manual Switch',
    category: 'Routing',
    summary: 'Manual 4-position selector switch rendered directly on the canvas card (Branch A, Branch B, Branch C, or Bypass -> Next). Switching live updates the running node and persists to SQLite without resetting caches.',
    outputs: ['Branch A', 'Branch B', 'Branch C', 'Next (Bypass)'],
    liveControls: ['Active Branch (live buttons, highlights active wire)'],
    properties: [
      { name: 'Active Branch', defaultVal: 'BranchA', details: 'Live inline selector: BranchA | BranchB | BranchC | Bypass.' },
      { name: 'Branch A / B / C Label', defaultVal: 'A / B / C', details: 'Custom button text displayed on the node card.' },
      { name: 'Fallback To Next', defaultVal: 'true', details: 'Fall through to Next when the currently selected branch is not connected.' },
    ],
    tip: 'Great for quickly toggling between two upstreams, maintenance mode, or enabling/bypassing an experimental branch.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsAuthoritativeServer',
    displayName: 'Authoritative DNS (Zones)',
    category: 'Resolvers',
    summary: 'Answers queries for zones defined on the DNS Zones page (A, AAAA, CNAME, UTF-8 multi-chunk TXT, MX, NS, SOA, PTR, SRV, CAA, dynamic InterfaceA/AAAA, and ACME DNS-01). Unknown zones route to Fallback. Note: AXFR/IXFR zone transfers are not implemented and return empty NODATA + SOA.',
    outputs: ['Fallback'],
    properties: [],
    tip: 'The unused Next link is hidden because non-authoritative queries always take Fallback. Connect Fallback to DNS Cache (FusionCache).',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsCacheNode',
    displayName: 'DNS Cache (FusionCache)',
    category: 'Resolvers',
    summary: 'Two-tier DNS cache combining a zero-allocation L1 struct dictionary with FusionCache. Supports adaptive per-record TTL, 0x20 casing preservation, AdGuard-style optimistic fail-safe (serve stale immediately + refresh in background), eager refresh, and proactive hot-domain background updates.',
    outputs: ['Next'],
    liveControls: ['Optimistic Caching (live toggle)', 'L1 Entries & Hot Keys (read-only stats)'],
    actions: ['Clear Cache'],
    properties: [
      { name: 'Min TTL (Seconds)', defaultVal: '5', details: 'Minimum TTL applied to cached positive answers.' },
      { name: 'Max TTL (Seconds)', defaultVal: '86400', details: 'Maximum TTL applied to cached positive answers.' },
      { name: 'Optimistic Caching', defaultVal: 'true', details: 'Live inline toggle: serve stale cached answers immediately while refreshing in the background.' },
      { name: 'Stale Max Duration (Minutes)', defaultVal: '1440', details: 'Maximum age a stale entry stays eligible for optimistic fail-safe.' },
      { name: 'Stale Response TTL (Seconds)', defaultVal: '5', details: 'TTL returned to clients when serving a stale entry.' },
      { name: 'Eager Refresh (%)', defaultVal: '85', details: 'Start async refresh on hit once this percentage of TTL has elapsed (0 = disabled).' },
      { name: 'Proactive Hot Refresh', defaultVal: 'true', details: 'Periodically refresh frequently queried hot domains before they expire.' },
      { name: 'Hot Threshold (Hits)', defaultVal: '5', details: 'Minimum hit count required for a key to join proactive refresh.' },
      { name: 'Hot Refresh Max Keys', defaultVal: '256', details: 'Maximum tracked hot domains kept warm in the background.' },
      { name: 'Cache Negative Responses', defaultVal: 'true', details: 'Cache NXDOMAIN and empty NOERROR (NODATA) responses.' },
      { name: 'Negative TTL (Seconds)', defaultVal: '30', details: 'TTL for cached negative answers.' },
    ],
    tip: 'Place after policy/filter checks and before Upstream Resolvers. Click Clear Cache on the card to flush L1, hot tracker, and FusionCache entries at once.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsMultiUpstream',
    displayName: 'Multi Upstream Resolver',
    category: 'Resolvers',
    summary: 'Forwards DNS queries to one or more upstream servers over UDP, TCP, DoT, DoQ, or DoH using pooled sockets and selectable failover/balancing strategies.',
    outputs: ['Fallback (on total failure)'],
    liveControls: ['Strategy (live inline)'],
    properties: [
      { name: 'Upstreams', defaultVal: '["tls://1.1.1.1:853#one.one.one.one"]', details: 'Supported URI schemes: udp://, tcp://, tls://host:port#sni, quic://, https://.../dns-query.' },
      { name: 'Strategy', defaultVal: 'Sequential', details: 'Live inline selector: Sequential | RoundRobin | Random | ParallelFirst.' },
      { name: 'Max Attempts', defaultVal: '2', details: 'Maximum upstream servers tried per query.' },
      { name: 'Timeout (ms)', defaultVal: '3000', details: 'Per-upstream request timeout in milliseconds.' },
    ],
    tip: 'Prefer tls://1.1.1.1:853#one.one.one.one or udp:// endpoints for best latency and connection reuse.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsRecursiveResolver',
    displayName: 'Recursive Resolver (Root Hints)',
    category: 'Resolvers',
    summary: 'Standalone iterative DNS resolver starting directly from IANA Root Hints (or custom root server IPs), with optional DNSSEC validation and 0x20 mixed-case checks.',
    outputs: ['Next', 'Fallback'],
    actions: ['Clear Cache'],
    properties: [
      { name: 'Validate DNSSEC', defaultVal: 'false', details: 'Validate cryptographic signatures from root DS trust anchors (rebuilds resolver on apply).' },
      { name: 'Query Timeout (ms)', defaultVal: '3000', details: 'Timeout per iterative referral query.' },
      { name: 'Max Referrals', defaultVal: '20', details: 'Maximum delegation hops permitted per query.' },
      { name: 'Enable 0x20 Validation', defaultVal: 'false', details: 'Require authoritative NS replies to echo randomized mixed-case query labels.' },
      { name: 'Custom Root Hints', defaultVal: '[]', details: 'Optional override root server IPs (empty = built-in IANA root hints).' },
    ],
    tip: 'Place behind DNS Cache (FusionCache) and wire Fallback to Multi Upstream Resolver as a safety net. Use Clear Cache on the card to flush internal referral caches.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsSimpleUpstream',
    displayName: 'Simple Upstream (1 IP)',
    category: 'Resolvers',
    summary: 'Lightweight forwarder to a single plain UDP/TCP DNS IP address on port 53 (great for routers, LAN resolvers, or Docker DNS).',
    outputs: ['Next'],
    properties: [
      { name: 'Upstream IP', defaultVal: '1.1.1.1', details: 'Target IPv4 or IPv6 DNS server address.' },
      { name: 'Timeout (ms)', defaultVal: '3000', details: 'Socket timeout in milliseconds.' },
    ],
    tip: 'Pair with Route by Regex to forward internal LAN or corporate zones to a local DNS server.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsResponseGenerator',
    displayName: 'Block / Static Response',
    category: 'Responses',
    summary: 'Synthesizes NXDOMAIN, REFUSED, 0.0.0.0, empty NOERROR, or custom resource records (A, AAAA, TXT, CNAME, MX, INTERFACE_A, INTERFACE_AAAA). Terminates execution by default.',
    outputs: ['Next (only when Continue To Next = true)'],
    liveControls: ['Mode (live inline)'],
    properties: [
      { name: 'Mode', defaultVal: 'Records', details: 'Live inline selector: Records | NxDomain | Refused | NullIp | EmptyNoError.' },
      { name: 'Records', defaultVal: '[]', details: "Lines like 'A 203.0.113.10 60', 'INTERFACE_A 60', 'INTERFACE_AAAA 60', 'TXT \"ok\" 60'." },
      { name: 'Continue To Next', defaultVal: 'false', details: 'When false, stops the pipeline immediately after writing the response.' },
    ],
    tip: 'Switch Mode live right on the canvas card to flip a branch between NullIp, NxDomain, and Refused.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsGraphNotConfigured',
    displayName: 'Not Configured (NXDOMAIN)',
    category: 'Responses',
    summary: 'Safety fallback node that returns NXDOMAIN with a diagnostic TXT record and stops pipeline execution.',
    outputs: [],
    properties: [
      { name: 'Message', defaultVal: 'GraphNotConfiguredYet', details: 'Diagnostic TXT record value returned inside the answer section (TTL 0).' },
    ],
    tip: 'Used as the default placeholder when a pipeline graph has not been wired to an upstream or authoritative zone yet.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsHttpsRecordNode',
    displayName: 'HTTPS / SNI Proxy Target',
    category: 'Responses',
    summary: 'Synthesizes RFC 9460 HTTPS (Type 65) and optional A/AAAA answers pointing to your mendako_ingress SNI Proxy (IPv4 subnet, /67 HMAC IPv6, and Alt-Port) and automatically whitelists encrypted DNS clients.',
    outputs: ['Next'],
    liveControls: ['Authorize Encrypted DNS Clients (live toggle)'],
    properties: [
      { name: 'Use Ingress Proxy Targets', defaultVal: 'true', details: 'Pull live IPv4 subnet, /67 HMAC IPv6, and Alt-Port directly from mendako_ingress.' },
      { name: 'Authorize Encrypted DNS Clients', defaultVal: 'true', details: 'Live inline toggle: register DoH/DoT/DoQ client IP into the Tier 2 SNI proxy whitelist.' },
      { name: 'Answer A / AAAA Queries', defaultVal: 'true', details: 'Also emit matching A and AAAA records alongside Type 65 HTTPS.' },
      { name: 'Empty NODATA if Family Missing', defaultVal: 'true', details: 'Return empty NOERROR instead of leaking upstream IPs when a requested IPv4/IPv6 hint is absent.' },
      { name: 'ALPN Protocols', defaultVal: '["h2","h3"]', details: 'ALPN hint advertised inside SVCB/HTTPS answers.' },
      { name: 'Require Authorized Client', defaultVal: 'false', details: 'Skip proxy rewriting when DnsContext.Client lacks AllowSniProxyAccess.' },
    ],
    tip: 'Core bridge between DNS routing and authorized SNI proxying in mendako_ingress.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsInterfaceIpSelector',
    displayName: 'Interface / Manual IP',
    category: 'Responses',
    summary: 'Selects live IPv4/IPv6 addresses from host network interfaces (AutoPrimary / ByInterfaceName) or explicit Manual IPs. Can emit A/AAAA records directly or supply other nodes via GetPlugins<DnsInterfaceIpSelector>().',
    outputs: ['Next'],
    liveControls: ['Selection Mode (live inline)'],
    properties: [
      { name: 'Selection Mode', defaultVal: 'AutoPrimary', details: 'Live inline selector: AutoPrimary | ByInterfaceName | Manual.' },
      { name: 'Interface Name', defaultVal: '""', details: 'OS NIC name (e.g. eth0, ens3) used when Selection Mode is ByInterfaceName.' },
      { name: 'Manual IPs', defaultVal: '[]', details: 'Explicit IPv4/IPv6 addresses used when Selection Mode is Manual.' },
      { name: 'Address Family', defaultVal: 'Both', details: 'Both | Ipv4Only | Ipv6Only.' },
      { name: 'Address Scope', defaultVal: 'AllNonLoopback', details: 'AllNonLoopback | PublicOnly | PrivateOnly.' },
      { name: 'Write Response', defaultVal: 'false', details: 'When true, emits A/AAAA records directly onto DnsContext.Response.' },
      { name: 'TTL (Seconds)', defaultVal: '60', details: 'TTL applied to emitted records when Write Response is enabled.' },
    ],
    tip: 'Ideal on hosts with dynamic IPs or multiple NICs where hardcoding A/AAAA addresses is brittle.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsTtlManager',
    displayName: 'TTL Limiter / Override',
    category: 'Responses',
    summary: 'Calls Next and then clamps or overrides TTL values across all non-OPT resource records in the answer, authority, and additional sections.',
    outputs: ['Next'],
    properties: [
      { name: 'Min TTL (Seconds)', defaultVal: '0', details: 'Lower bound applied to TTLs (0 = disabled).' },
      { name: 'Max TTL (Seconds)', defaultVal: '0', details: 'Upper bound applied to TTLs (0 = disabled).' },
      { name: 'Override TTL (Seconds)', defaultVal: '0', details: 'When > 0, replaces every non-OPT record TTL with this fixed value.' },
    ],
    tip: 'Place between DNS Cache and Upstream if you want to clamp extremely short or excessively long upstream TTLs before caching.',
  },
];

function prop(key: string, label: string, value: unknown): NodeProperty {
  return {
    key,
    label,
    readOnly: true,
    kind: typeof value === 'boolean' ? 'boolean' : typeof value === 'number' ? 'number' : Array.isArray(value) ? 'array' : 'string',
    value,
  };
}

function makeNode(
  id: string,
  scriptFullName: string,
  visibleName: string,
  x: number,
  y: number,
  color: string,
  links: NodeLink[],
  properties: NodeProperty[] = [],
  isEnter = false,
  description?: string,
): PipelineNode {
  return {
    id,
    scriptFullName,
    isEnter,
    graphObject: { visibleName, description: description ?? null, x, y, color },
    properties,
    links,
  };
}

export function buildOverviewPipeline(env: WikiEnvContext): PipelineNode[] {
  return [
    makeNode('enter', 'Mendako.Scripts.Default.Dns.DnsEnter', 'DNS Entry', 20, 120, '#3b82f6', [
      { key: 'Next', label: 'Next', targetId: 'amp' },
    ], [], true, `UDP/TCP :53 · DoT/DoQ :853`),
    makeNode('amp', 'Mendako.Scripts.Default.Dns.DnsAmplificationFilter', 'Anti-Amplification', 250, 120, '#f59e0b', [
      { key: 'Next', label: 'Next', targetId: 'auth' },
    ], [prop('MaxUdpResponseBytes', 'Max UDP Response Bytes', 100)], false, 'Force TCP >100B'),
    makeNode('auth', 'Mendako.Scripts.Default.Dns.DnsAuthoritativeServer', 'Authoritative Zones', 500, 120, '#8b5cf6', [
      { key: 'Fallback', label: 'Fallback', targetId: 'cache' },
    ], [prop('Zone', 'Example Active Zone', env.domain)], false, `Serves ${env.domain}`),
    makeNode('cache', 'Mendako.Scripts.Default.Dns.DnsCacheNode', 'DNS Cache (L1 + Fusion)', 760, 120, '#10b981', [
      { key: 'Next', label: 'Next', targetId: 'up' },
    ], [prop('MinTtl', 'Min TTL (s)', 5), prop('EagerRefresh', 'Eager Refresh (%)', 85)], false, 'Zero-alloc L1 hit path'),
    makeNode('up', 'Mendako.Scripts.Default.Dns.DnsMultiUpstream', 'Multi Upstream', 1020, 120, '#06b6d4', [
      { key: 'Fallback', label: 'Fallback', targetId: null },
    ], [prop('Upstreams', 'Upstreams', ['tls://1.1.1.1:853#one.one.one.one', 'tls://8.8.8.8:853#dns.google'])], false, 'DoT Round-Robin'),
  ];
}

export function buildFilteringPipeline(env: WikiEnvContext): PipelineNode[] {
  return [
    makeNode('enter', 'Mendako.Scripts.Default.Dns.DnsEnter', 'DNS Entry', 20, 140, '#3b82f6', [
      { key: 'Next', label: 'Next', targetId: 'filter' },
    ], [], true),
    makeNode('filter', 'Mendako.Scripts.Default.Dns.DnsDomainListFilter', 'Route by Domain List', 250, 140, '#ef4444', [
      { key: 'OnMatch', label: 'On Match', targetId: 'block' },
      { key: 'Fallback', label: 'Fallback', targetId: 'split' },
    ], [prop('ListName', 'Domain List', env.listName)], false, `Matches ${env.listName}`),
    makeNode('block', 'Mendako.Scripts.Default.Dns.DnsResponseGenerator', 'NXDOMAIN Response', 560, 20, '#dc2626', [
      { key: 'Next', label: 'Next', targetId: null },
    ], [prop('Mode', 'Mode', 'NxDomain'), prop('ContinueToNext', 'Continue To Next', false)], false, 'Terminates query'),
    makeNode('split', 'Mendako.Scripts.Default.Dns.DnsSplitMerge', 'Split & Merge', 560, 210, '#a855f7', [
      { key: 'Branches', label: 'Branch', isCollection: true, targetIds: ['allow_list', 'threat_list'] },
      { key: 'OnBlocked', label: 'On Blocked', targetId: 'block' },
      { key: 'Next', label: 'Next', targetId: 'cache' },
    ], [prop('MergeMode', 'Merge Mode', 'AllowOverridesBlock')], false, 'Evaluates multiple branches'),
    makeNode('allow_list', 'Mendako.Scripts.Default.Dns.DnsSetVerdict', 'Allow Override Branch', 870, 130, '#22c55e', [
      { key: 'Next', label: 'Next', targetId: null },
    ], [prop('Verdict', 'Verdict', 'Allow')], false, 'AllowOverridesBlock'),
    makeNode('threat_list', 'Mendako.Scripts.Default.Dns.DnsSetVerdict', 'Security Block Branch', 870, 250, '#f97316', [
      { key: 'Next', label: 'Next', targetId: null },
    ], [prop('Verdict', 'Verdict', 'Block')], false, 'Marks Block verdict'),
    makeNode('cache', 'Mendako.Scripts.Default.Dns.DnsCacheNode', 'Cache -> Upstream', 870, 360, '#10b981', [
      { key: 'Next', label: 'Next', targetId: null },
    ], [], false, 'Resolved clean queries'),
  ];
}

export function buildClientsZonesPipeline(env: WikiEnvContext): PipelineNode[] {
  return [
    makeNode('enter', 'Mendako.Scripts.Default.Dns.DnsEnter', 'DNS Entry', 20, 120, '#3b82f6', [
      { key: 'Next', label: 'Next', targetId: 'id' },
    ], [], true),
    makeNode('id', 'Mendako.Scripts.Default.Dns.DnsClientIdentifyNode', 'Identify Client', 250, 120, '#6366f1', [
      { key: 'Next', label: 'Next', targetId: 'chk' },
      { key: 'OnUnidentified', label: 'Unidentified', targetId: 'refuse' },
    ], [prop('CacheTtl', 'Cache TTL (s)', 60)], false, `Matches /${env.clientToken}/dns-query & ${env.clientAlias}`),
    makeNode('chk', 'Mendako.Scripts.Default.Dns.DnsClientCheckNode', 'Check Client', 540, 80, '#8b5cf6', [
      { key: 'OnMatch', label: 'On Match', targetId: 'auth' },
      { key: 'Fallback', label: 'Fallback', targetId: 'refuse' },
    ], [prop('Mode', 'Check Mode', 'AnyActiveClient'), prop('ClientName', 'Example Client', env.clientName)]),
    makeNode('refuse', 'Mendako.Scripts.Default.Dns.DnsResponseGenerator', 'Refuse Unauthorized', 540, 240, '#dc2626', [
      { key: 'Next', label: 'Next', targetId: null },
    ], [prop('Mode', 'Mode', 'Refused')]),
    makeNode('auth', 'Mendako.Scripts.Default.Dns.DnsAuthoritativeServer', 'Authoritative Zones', 840, 80, '#10b981', [
      { key: 'Fallback', label: 'Fallback', targetId: 'cache' },
    ], [prop('Zone', 'Zone', env.domain)], false, 'Local zones first'),
    makeNode('cache', 'Mendako.Scripts.Default.Dns.DnsCacheNode', 'Cache -> Upstream', 1100, 80, '#06b6d4', [
      { key: 'Next', label: 'Next', targetId: null },
    ], []),
  ];
}

export function buildSniProxyPipeline(env: WikiEnvContext): PipelineNode[] {
  return [
    makeNode('enter', 'Mendako.Scripts.Default.Dns.DnsEnter', 'DNS Entry', 20, 130, '#3b82f6', [
      { key: 'Next', label: 'Next', targetId: 'id' },
    ], [], true),
    makeNode('id', 'Mendako.Scripts.Default.Dns.DnsClientIdentifyNode', 'Identify Client', 240, 130, '#6366f1', [
      { key: 'Next', label: 'Next', targetId: 'proxy_list' },
    ], [], false, `Resolves ${env.clientName}`),
    makeNode('proxy_list', 'Mendako.Scripts.Default.Dns.DnsDomainListFilter', 'SNI Proxy List', 490, 130, '#f59e0b', [
      { key: 'OnMatch', label: 'On Match', targetId: 'https_node' },
      { key: 'Fallback', label: 'Fallback', targetId: 'cache' },
    ], [prop('ListName', 'Domain List', env.listName)], false, 'Domains routed via SNI Proxy'),
    makeNode('https_node', 'Mendako.Scripts.Default.Dns.DnsHttpsRecordNode', 'HTTPS / SNI Proxy Target', 800, 30, '#22c55e', [
      { key: 'Next', label: 'Next', targetId: null },
    ], [
      prop('UseIngressProxyTargets', 'Use Ingress Proxy Targets', true),
      prop('Ipv4Subnet', 'Allocated IPv4 Pool', env.ipv4Subnet),
      prop('Ipv6Prefix', 'Stateless IPv6 /67 Prefix', env.ipv6Prefix),
      prop('AuthorizeEncryptedClient', 'Whitelist DoH/DoT/DoQ Client', true),
      prop('RequireAuthorizedClient', 'Require Authorized Client', true),
    ], false, 'Emits HTTPS Type 65 + A/AAAA + auth'),
    makeNode('cache', 'Mendako.Scripts.Default.Dns.DnsCacheNode', 'Cache -> Direct Resolve', 800, 230, '#06b6d4', [
      { key: 'Next', label: 'Next', targetId: null },
    ], [], false, 'Unproxied queries go direct'),
  ];
}

export function buildCustomScriptPipeline(env: WikiEnvContext): PipelineNode[] {
  return [
    makeNode('enter', 'Mendako.Scripts.Default.Dns.DnsEnter', 'DNS Entry', 20, 140, '#3b82f6', [
      { key: 'Next', label: 'Next', targetId: 'rl' },
    ], [], true),
    makeNode('rl', 'Mendako.Scripts.Default.Dns.DnsRateLimitNode', 'Rate Limiter', 240, 140, '#f59e0b', [
      { key: 'Next', label: 'Next', targetId: 'route' },
      { key: 'OnExceeded', label: 'On Exceeded', targetId: null },
    ], [prop('RequestsPerWindow', 'Requests / Window', 120)], false, '120 req/s / IP'),
    makeNode('route', 'Mendako.Scripts.Default.Dns.DnsRoute', 'Route (Corp Regex)', 500, 140, '#a855f7', [
      { key: 'Next', label: 'Next', targetId: 'corp_up' },
      { key: 'Fallback', label: 'Fallback', targetId: 'custom_http' },
    ], [prop('Pattern', 'Regex', `(^|\\.)${env.domain.replace(/\./g, '\\.')}$`)], false, 'Split corporate vs internet'),
    makeNode('corp_up', 'Mendako.Scripts.Default.Dns.DnsSimpleUpstream', 'Internal Resolver', 800, 40, '#38bdf8', [
      { key: 'Next', label: 'Next', targetId: null },
    ], [prop('UpstreamIp', 'Upstream IP', env.ipv4)]),
    makeNode('custom_http', 'Custom.Scripts.HttpThreatCheckScript', 'HttpThreatCheck (Custom C#)', 800, 230, '#10b981', [
      { key: 'Next', label: 'Next', targetId: 'cache' },
      { key: 'OnBlocked', label: 'On Blocked', targetId: 'nx' },
    ], [prop('Helper', 'HTTP Client', 'base.GetHttpClient()')], false, 'Uses pooled IHttpClientFactory'),
    makeNode('nx', 'Mendako.Scripts.Default.Dns.DnsResponseGenerator', 'NXDOMAIN', 1100, 150, '#dc2626', [
      { key: 'Next', label: 'Next', targetId: null },
    ], [prop('Mode', 'Mode', 'NxDomain')]),
    makeNode('cache', 'Mendako.Scripts.Default.Dns.DnsCacheNode', 'DNS Cache -> Upstream', 1100, 290, '#06b6d4', [
      { key: 'Next', label: 'Next', targetId: null },
    ], []),
  ];
}
