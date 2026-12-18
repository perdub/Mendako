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
  properties: { name: string; defaultVal?: string; details: string }[];
  tip: string;
}

export const NODE_CATALOG: NodeDocEntry[] = [
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsEnter',
    displayName: 'DNS Entry',
    category: 'Core',
    summary: 'Root entry point for every incoming DNS request (UDP/TCP :53, DoT :853, DoQ :853, DoH /dns-query).',
    outputs: ['Next'],
    properties: [],
    tip: 'Every active DNS Pipeline starts from a single DNS Entry node.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsClientIdentifyNode',
    displayName: 'Identify Client (FusionCache)',
    category: 'Clients',
    summary: 'Matches incoming queries against configured Clients by DoH token path, DoT/DoQ/DoH subdomain alias, or source IP/CIDR using FusionCache and sets DnsContext.Client.',
    outputs: ['Next', 'On Unidentified (Optional)'],
    properties: [
      { name: 'Cache TTL (Seconds)', defaultVal: '60', details: 'Duration to cache resolved client lookups.' },
      { name: 'Include Disabled Clients', defaultVal: 'false', details: 'Attach disabled clients onto DnsContext.Client so downstream checks can still inspect them.' },
    ],
    tip: 'Place early in the pipeline before Check Client or HTTPS / SNI Proxy Target.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsClientCheckNode',
    displayName: 'Check Client',
    category: 'Clients',
    summary: 'Pure router that evaluates DnsContext.Client (AnyActiveClient, SniProxyAllowed, SpecificClientName, or HasTag) and branches to On Match or Fallback.',
    outputs: ['On Match', 'Fallback'],
    properties: [
      { name: 'Check Mode', defaultVal: 'AnyActiveClient', details: 'AnyActiveClient | SniProxyAllowed | SpecificClientName | HasTag.' },
      { name: 'Client Name', defaultVal: '(dropdown)', details: 'Target client name when Check Mode is SpecificClientName.' },
      { name: 'Tag / Token', defaultVal: '""', details: 'Tag or token matched when Check Mode is HasTag.' },
    ],
    tip: 'Use Fallback -> Block / Static Response (Mode = Refused) to lock down a private resolver.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsAmplificationFilter',
    displayName: 'Anti-Amplification (Force TCP)',
    category: 'Security',
    summary: 'Resolves downstream and upgrades oversized UDP responses (> Max UDP Response Bytes) or ANY / DNSKEY (DO=1) UDP queries to TCP (TC=1).',
    outputs: ['Next'],
    properties: [
      { name: 'Max UDP Response Bytes', defaultVal: '100', details: 'Threshold above which UDP responses return TC=1 so legitimate clients retry over TCP.' },
      { name: 'Force TCP On ANY / DNSKEY (DO=1)', defaultVal: 'true', details: 'Immediately truncate high-amplification UDP ANY / DNSKEY queries before resolving.' },
    ],
    tip: 'Always enable before public Authoritative DNS Zones to prevent DNS reflection attacks.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsRateLimitNode',
    displayName: 'Rate Limiter',
    category: 'Security',
    summary: 'Token-bucket rate limiter per Client IP, /24 or /64 subnet, or domain with bounded memory.',
    outputs: ['Next', 'On Exceeded'],
    properties: [
      { name: 'Requests Per Window', defaultVal: '120', details: 'Burst and token refill cap per window.' },
      { name: 'Window (Seconds)', defaultVal: '1', details: 'Refill window length.' },
      { name: 'Scope', defaultVal: 'ClientIp', details: 'ClientIp | Subnet24Or64 | Domain | ClientAndDomain.' },
      { name: 'On Limit Action', defaultVal: 'Refuse', details: 'Refuse | SlipToTcp | Drop | RouteOnly.' },
      { name: 'Ignore Loopback', defaultVal: 'true', details: 'Bypass limits for local diagnostics / loopbacks.' },
      { name: 'Max Tracked Clients', defaultVal: '65536', details: 'Memory cap against random-source UDP floods.' },
    ],
    tip: 'Connect On Exceeded if On Limit Action is set to RouteOnly, or let it drop/refuse automatically.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsDomainListFilter',
    displayName: 'Route by Domain List',
    category: 'Routing',
    summary: 'Routes queried domain against a virtual Domain List (URLs, custom domains, exceptions, nested @list references) via lock-free FlatDomainTrie.',
    outputs: ['On Match', 'Fallback'],
    properties: [
      { name: 'Domain List', defaultVal: '(dropdown)', details: 'Select any virtual Domain List defined on the Domain Lists page.' },
    ],
    tip: 'Pure router: connect On Match to Block / Static Response (NxDomain) or to HTTPS / SNI Proxy Target.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsSplitMerge',
    displayName: 'Split & Merge Branches',
    category: 'Filtering',
    summary: 'Evaluates multiple branches (sequentially or in parallel), combines their FilterVerdict flags, and routes to On Blocked or Next.',
    outputs: ['Branches (#1..#N)', 'On Blocked', 'Next'],
    properties: [
      { name: 'Execution Mode', defaultVal: 'Sequential', details: 'Sequential or Parallel.' },
      { name: 'Merge Mode', defaultVal: 'BlockWins', details: 'BlockWins | AllowOverridesBlock | AllMustAllow.' },
    ],
    tip: 'Combine with Mark Verdict (Block / Allow) inside branches so Allow lists can whitelist items from blocklists.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsSetVerdict',
    displayName: 'Mark Verdict (Block / Allow)',
    category: 'Filtering',
    summary: 'Marks Block, Allow, or Reset on DnsContext.Verdict (without ending execution) and continues to Next.',
    outputs: ['Next'],
    properties: [
      { name: 'Verdict', defaultVal: 'Block', details: 'Block | Allow | Reset.' },
    ],
    tip: 'Designed for branches inside Split & Merge Branches.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsIpFilterNode',
    displayName: 'IP / GeoIP / ASN / Spamhaus Filter',
    category: 'Filtering',
    summary: 'Matches client IP or resolved A/AAAA answer IPs against CIDR subnets, Country, City (EN), ASN, Provider/Org, VPN/Proxy/Tor/Hosting flags (slim perdub/Merged-IP-Data MMDB), and separate auto-updating Spamhaus DROP feeds.',
    outputs: ['Match', 'NoMatch'],
    properties: [
      { name: 'Target Mode', defaultVal: 'ClientIp', details: 'ClientIp | AnswerIps | ClientOrAnswer (live inline selector on card).' },
      { name: 'Use Spamhaus DROP', defaultVal: 'false', details: 'Match IPs listed in Spamhaus DROP v4+v6 (live inline toggle on card).' },
      { name: 'CIDRs / Subnets', defaultVal: '""', details: 'Comma or newline-separated IPv4/IPv6 CIDR ranges (e.g. 10.0.0.0/8, 2001:db8::/32).' },
      { name: 'Countries (ISO)', defaultVal: '""', details: 'ISO country codes (e.g. RU, DE, NL, US).' },
      { name: 'Cities (English)', defaultVal: '""', details: 'Case-insensitive substring match against English city names.' },
      { name: 'ASNs', defaultVal: '""', details: 'Comma or newline-separated ASNs (e.g. AS13335, 15169).' },
      { name: 'Providers / Org', defaultVal: '""', details: 'Substring match against AS organization or AS domain (e.g. Cloudflare, Hetzner).' },
      { name: 'Match Proxy / VPN / Tor / Hosting / CDN / Anonymous', defaultVal: 'false', details: 'Boolean flags from the merged MMDB.' },
      { name: 'Custom GeoIP URL', defaultVal: '""', details: 'Optional MMDB URL; defaults to the slim perdub/Merged-IP-Data latest release.' },
      { name: 'GeoIP DB / Spamhaus DROP', defaultVal: 'read-only', details: 'Live read-only stats on the card with Update GeoIP DB and Update Spamhaus buttons.' },
    ],
    tip: 'Place before Upstream when filtering ClientIp, or after Cache/Upstream when filtering resolved AnswerIps.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsRoute',
    displayName: 'Route by Regex',
    category: 'Routing',
    summary: 'Routes domains matching a C# regular expression to Next, and all other domains to Fallback.',
    outputs: ['Next', 'Fallback'],
    properties: [
      { name: 'Regex to match', defaultVal: '.*', details: 'Case-insensitive regex pattern matched against NormalizedDomain.' },
    ],
    tip: 'Useful for Split-DNS, e.g. (^|\\.)corp\\.internal$ -> internal resolver IP.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsRecordTypeRoute',
    displayName: 'Route by Record Type',
    category: 'Routing',
    summary: 'Routes DNS queries by question RecordType (A, AAAA, TXT, HTTPS, etc.) to Next or Fallback.',
    outputs: ['Next', 'Fallback'],
    properties: [
      { name: 'Record Types', defaultVal: '["A","Aaaa"]', details: 'Question record types routed to Next.' },
    ],
    tip: 'Use to route HTTPS (Type 65) or A/AAAA queries to a separate branch while passing MX/TXT straight through.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsSwitch',
    displayName: 'Manual Switch',
    category: 'Routing',
    summary: 'Manual 4-position selector switch (Branch A, Branch B, Branch C, or Bypass -> Next). Uses [Property(ShowOnNode = true, Live = true)] to render live controls directly on the canvas card.',
    outputs: ['Branch A', 'Branch B', 'Branch C', 'Next (Bypass)'],
    properties: [
      { name: 'Active Branch', defaultVal: 'BranchA', details: 'BranchA | BranchB | BranchC | Bypass (live inline control on node card).' },
      { name: 'Branch A / B / C Label', defaultVal: 'A / B / C', details: 'Optional custom button labels displayed on the switch card.' },
      { name: 'Fallback To Next', defaultVal: 'true', details: 'Fall through to Next when the selected branch is unwired.' },
    ],
    tip: 'Click a position directly on the card when the graph has no unsaved structural edits to switch live without wiping caches.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsAuthoritativeServer',
    displayName: 'Authoritative DNS (Zones)',
    category: 'Resolvers',
    summary: 'Answers queries for zones configured in DNS Zones (A, AAAA, CNAME, TXT, MX, NS, SOA, SRV, CAA, InterfaceA/AAAA, ACME DNS-01); misses go to Fallback.',
    outputs: ['Fallback'],
    properties: [],
    tip: 'Connect Fallback to DNS Cache (FusionCache) so non-authoritative queries resolve upstream.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsCacheNode',
    displayName: 'DNS Cache (FusionCache)',
    category: 'Resolvers',
    summary: 'Two-tier L1 zero-allocation struct cache + FusionCache with 0x20 casing preservation, Fail-Safe stale serving, Eager Refresh, and proactive hot updates.',
    outputs: ['Next'],
    properties: [
      { name: 'Min TTL (Seconds)', defaultVal: '5', details: 'Floor TTL for cached positive records.' },
      { name: 'Max TTL (Seconds)', defaultVal: '86400', details: 'Ceiling TTL for cached positive records.' },
      { name: 'Optimistic Caching', defaultVal: 'true', details: 'Serve stale cache entries instantly while refreshing in the background.' },
      { name: 'Stale Max Duration (Minutes)', defaultVal: '1440', details: 'Maximum age of Fail-Safe stale entries.' },
      { name: 'Eager Refresh (%)', defaultVal: '85', details: 'Trigger async refresh once this % of TTL has elapsed.' },
      { name: 'Proactive Hot Refresh', defaultVal: 'true', details: 'Keep top hot domains fresh automatically before expiry.' },
      { name: 'Cache Negative Responses', defaultVal: 'true', details: 'Cache NXDOMAIN / NODATA for Negative TTL.' },
      { name: 'L1 Entries / Hot Keys', defaultVal: 'read-only', details: 'Live read-only counters displayed directly on the node card with a Clear Cache button.' },
    ],
    tip: 'Place after client/filter checks and before Upstream Resolvers so blocked or private policies are not bypassed. Use the Clear Cache button on the card to flush L1, hot tracker, and FusionCache entries.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsMultiUpstream',
    displayName: 'Multi Upstream Resolver',
    category: 'Resolvers',
    summary: 'Forwards queries to one or multiple upstream resolvers over UDP, TCP, DoT, DoQ, or DoH using Sequential, RoundRobin, Random, or ParallelFirst.',
    outputs: ['Fallback (on total failure)'],
    properties: [
      { name: 'Upstreams', defaultVal: '["tls://1.1.1.1:853#one.one.one.one"]', details: 'URIs: udp://, tcp://, tls://host:port#sni, quic://, https://.../dns-query.' },
      { name: 'Strategy', defaultVal: 'Sequential', details: 'Sequential | RoundRobin | Random | ParallelFirst.' },
      { name: 'Max Attempts', defaultVal: '2', details: 'Maximum upstream endpoints tried per query.' },
      { name: 'Timeout (ms)', defaultVal: '3000', details: 'Per-upstream request timeout.' },
    ],
    tip: 'Prefer tls://1.1.1.1:853#one.one.one.one or persistent udp:// upstreams (uses pooled sockets).',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsRecursiveResolver',
    displayName: 'Recursive Resolver (Root Hints)',
    category: 'Resolvers',
    summary: 'Performs standalone iterative resolution starting from IANA Root Hints (or custom root IPs) with optional DNSSEC validation and 0x20 checks.',
    outputs: ['Next', 'Fallback'],
    properties: [
      { name: 'Validate DNSSEC', defaultVal: 'false', details: 'Validate cryptographic signatures from root DS trust anchors.' },
      { name: 'Query Timeout (ms)', defaultVal: '3000', details: 'Timeout per referral query.' },
      { name: 'Max Referrals', defaultVal: '20', details: 'Maximum iterative delegation hops allowed per query.' },
      { name: 'Enable 0x20 Validation', defaultVal: 'false', details: 'Verify authoritative NS replies echo mixed-case query labels.' },
      { name: 'Custom Root Hints', defaultVal: '[]', details: 'Optional override IPs for root servers (empty = built-in IANA root hints).' },
    ],
    tip: 'Place behind DNS Cache (FusionCache) and optionally wire Fallback to Multi Upstream Resolver.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsSimpleUpstream',
    displayName: 'Simple Upstream (1 IP)',
    category: 'Resolvers',
    summary: 'Lightweight forwarder to a single plain UDP/TCP DNS IP address (for LAN, corporate, or Docker internal resolvers).',
    outputs: ['Next'],
    properties: [
      { name: 'Upstream IP', defaultVal: '1.1.1.1', details: 'Target DNS IPv4/IPv6 address (port 53).' },
      { name: 'Timeout (ms)', defaultVal: '3000', details: 'Socket timeout.' },
    ],
    tip: 'Use with Route by Regex to forward private LAN zones to a router or internal AD DNS.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsResponseGenerator',
    displayName: 'Block / Static Response',
    category: 'Responses',
    summary: 'Synthesizes NXDOMAIN, REFUSED, 0.0.0.0, Empty NOERROR, or custom resource records including dynamic INTERFACE_A and INTERFACE_AAAA host IPs.',
    outputs: ['Next (only when Continue To Next = true)'],
    properties: [
      { name: 'Mode', defaultVal: 'Records', details: 'Records | NxDomain | Refused | NullIp | EmptyNoError.' },
      { name: 'Records', defaultVal: '[]', details: "Lines like 'A 203.0.113.10 60', 'INTERFACE_A 60', 'INTERFACE_AAAA 60', 'TXT \"ok\" 60'." },
      { name: 'Continue To Next', defaultVal: 'false', details: 'By default terminates execution when a response is written.' },
    ],
    tip: 'Use Mode = NxDomain on Domain List Filter On Match, or INTERFACE_A/AAAA for local overrides.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsHttpsRecordNode',
    displayName: 'HTTPS / SNI Proxy Target',
    category: 'Responses',
    summary: 'Generates RFC 9460 HTTPS (Type 65) and optional A/AAAA answers pointing to SNI Proxy (IPv4 subnet + /67 IPv6 HMAC + Alt-Port) and whitelists encrypted DNS clients.',
    outputs: ['Next'],
    properties: [
      { name: 'Use Ingress Proxy Targets', defaultVal: 'true', details: 'Pull live IPv4 subnet, /67 HMAC IPv6, and Alt-Port from mendako_ingress.' },
      { name: 'Authorize Encrypted DNS Clients', defaultVal: 'true', details: 'Register DoH/DoT/DoQ client IP into Tier 2 sliding whitelist.' },
      { name: 'Answer A / AAAA Queries', defaultVal: 'true', details: 'Also synthesize A and AAAA records alongside Type 65 HTTPS.' },
      { name: 'Empty NODATA if Family Missing', defaultVal: 'true', details: 'Return empty NOERROR instead of leaking upstream IPs if IPv4 or IPv6 hint is absent.' },
      { name: 'ALPN Protocols', defaultVal: '["h2","h3"]', details: 'ALPN hint inside SVCB/HTTPS record.' },
      { name: 'Require Authorized Client', defaultVal: 'false', details: 'Delegate to Next untouched if DnsContext.Client lacks AllowSniProxyAccess.' },
    ],
    tip: 'Core node connecting DNS resolution directly to authorized mendako_ingress SNI Proxy.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsInterfaceIpSelector',
    displayName: 'Interface / Manual IP',
    category: 'Responses',
    summary: 'Reads live host network interface IPs (AutoPrimary or ByInterfaceName) or Manual IPs and writes A/AAAA records.',
    outputs: ['Next'],
    properties: [
      { name: 'Selection Mode', defaultVal: 'AutoPrimary', details: 'AutoPrimary | ByInterfaceName | Manual.' },
      { name: 'Interface Name', defaultVal: 'eth0', details: 'OS NIC name (e.g. eth0, ens3) when ByInterfaceName is active.' },
      { name: 'Address Family', defaultVal: 'Both', details: 'Both | IPv4Only | IPv6Only.' },
      { name: 'Address Scope', defaultVal: 'PublicOnly', details: 'AllNonLoopback | PublicOnly | PrivateOnly.' },
      { name: 'Write Response', defaultVal: 'true', details: 'Write A/AAAA records directly on DnsContext.' },
    ],
    tip: 'Use this on a VPS where the public IP changes dynamically or belongs to a secondary NIC.',
  },
  {
    fullName: 'Mendako.Scripts.Default.Dns.DnsTtlManager',
    displayName: 'TTL Limiter / Override',
    category: 'Responses',
    summary: 'Runs Next and clamps or overrides TTL values across all non-OPT response records (Min TTL, Max TTL, Override TTL).',
    outputs: ['Next'],
    properties: [
      { name: 'Min TTL (Seconds)', defaultVal: '0', details: 'Minimum allowed TTL (0 = off).' },
      { name: 'Max TTL (Seconds)', defaultVal: '0', details: 'Maximum allowed TTL (0 = off).' },
      { name: 'Override TTL (Seconds)', defaultVal: '0', details: 'Force fixed TTL on all records when > 0.' },
    ],
    tip: 'Place before DNS Cache if you want uniform cached TTLs for stubborn upstream domains.',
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
