export type PropertyKind = 'string' | 'number' | 'boolean' | 'enum' | 'array';

export interface GraphObjectData {
  visibleName?: string | null;
  description?: string | null;
  x: number;
  y: number;
  color?: string | null;
}

export interface NodeProperty {
  key: string;
  label: string;
  description?: string | null;
  readOnly: boolean;
  kind: PropertyKind;
  elementKind?: PropertyKind | null;
  value?: unknown;
  options?: string[] | null;
  showOnNode?: boolean;
  live?: boolean;
}

export type DnsRecordKind =
  | 'A'
  | 'Aaaa'
  | 'CName'
  | 'Txt'
  | 'Mx'
  | 'Ns'
  | 'Ptr'
  | 'Srv'
  | 'Caa'
  | 'InterfaceA'
  | 'InterfaceAAAA'
  | 'Svcb';

export interface DnsRecordDto {
  id: string;
  dnsZoneId: string;
  name: string;
  type: DnsRecordKind;
  value: string;
  ttl: number;
  priority: number;
  weight: number;
  port: number;
  enabled: boolean;
  isSystemManaged: boolean;
}

export interface DomainListDto {
  id: string;
  name: string;
  description: string;
  enabled: boolean;
  matchSubdomains: boolean;
  refreshIntervalHours: number;
  autoRefreshEnabled: boolean;
  urls: string[];
  domains: string[];
  excludeDomains: string[];
  referencedListIds: string[];
  compiledDomainCount: number;
  lastRefreshedAtUtc?: string | null;
  lastError?: string | null;
  updatedAtUtc: string;
  rawContent?: string;
}

export interface UpsertDomainListRequest {
  name: string;
  description?: string | null;
  enabled: boolean;
  matchSubdomains: boolean;
  refreshIntervalHours: number;
  autoRefreshEnabled: boolean;
  urls?: string[];
  domains?: string[];
  excludeDomains?: string[];
  referencedListIds?: string[];
  rawContent?: string | null;
}

export interface DomainListTestResult {
  domain: string;
  matched: boolean;
}

export interface IpListDto {
  id: string;
  name: string;
  description: string;
  enabled: boolean;
  refreshIntervalHours: number;
  autoRefreshEnabled: boolean;
  urls: string[];
  entries: string[];
  excludeEntries: string[];
  referencedListIds: string[];
  referencedListNames: string[];
  rawContent: string;
  lastEntryCount: number;
  runtimeRangeCount: number;
  lastRefreshedAtUtc?: string | null;
  lastError?: string | null;
  updatedAtUtc: string;
}

export interface UpsertIpListRequest {
  name: string;
  description?: string | null;
  enabled: boolean;
  refreshIntervalHours: number;
  autoRefreshEnabled: boolean;
  urls?: string[];
  entries?: string[];
  excludeEntries?: string[];
  referencedListIds?: string[];
  rawContent?: string | null;
}

export interface IpListTestResult {
  ip: string;
  matched: boolean;
}

export interface ScheduledJobDto {
  id: string;
  name: string;
  description: string;
  scriptName: string;
  cronExpression: string;
  enabled: boolean;
  timeoutSeconds: number;
  lastRunAtUtc?: string | null;
  nextRunAtUtc?: string | null;
  lastDurationMs?: number | null;
  lastStatus?: string | null;
  lastError?: string | null;
  runCount: number;
  isRunning: boolean;
  updatedAtUtc: string;
}

export interface UpsertScheduledJobRequest {
  name: string;
  description?: string | null;
  scriptName: string;
  cronExpression: string;
  enabled: boolean;
  timeoutSeconds: number;
}

export interface ScheduledScriptDescriptorDto {
  fullName: string;
  displayName: string;
  description: string;
  category: string;
}

export interface DnsZoneDto {
  id: string;
  name: string;
  primaryNs: string;
  adminEmail: string;
  serial: number;
  refresh: number;
  retry: number;
  expire: number;
  minimumTtl: number;
  enabled: boolean;
  records: DnsRecordDto[];
}

export interface UpsertDnsZoneRequest {
  name: string;
  primaryNs?: string | null;
  adminEmail?: string | null;
  serial?: number | null;
  refresh?: number | null;
  retry?: number | null;
  expire?: number | null;
  minimumTtl?: number | null;
  enabled: boolean;
}

export interface UpsertDnsRecordRequest {
  name: string;
  type: DnsRecordKind;
  value: string;
  ttl: number;
  priority?: number;
  weight?: number;
  port?: number;
  enabled: boolean;
}

export interface PipelineNodeLinkDtoPlaceholder {
  readonly _unused?: never;
}

export interface NodeLink {
  key: string;
  label: string;
  targetId?: string | null;
  isCollection?: boolean;
  targetIds?: (string | null)[];
}

export interface PipelineNodeActionDto {
  name: string;
  label: string;
  description?: string | null;
  confirm?: boolean;
}

export interface PipelineNode {
  id: string;
  scriptFullName: string;
  isEnter: boolean;
  graphObject: GraphObjectData;
  properties: NodeProperty[];
  links: NodeLink[];
  isMissing?: boolean;
  actions?: PipelineNodeActionDto[] | null;
}

export interface PipelineGraphDetails {
  id: string;
  name: string;
  scriptType: string;
  hash: string;
  enterId?: string | null;
  nodes: PipelineNode[];
}

export interface ScriptDescriptor {
  fullName: string;
  shortName: string;
  displayName?: string | null;
  category?: string | null;
  description?: string | null;
  properties: NodeProperty[];
  links: NodeLink[];
}

export interface SavePipelineNodePayload {
  id: string;
  scriptFullName: string;
  graphObject: GraphObjectData;
  properties: Record<string, unknown>;
  links: Record<string, string | null>;
  multiLinks?: Record<string, (string | null)[]>;
}

export interface SavePipelineGraphPayload {
  enterId?: string | null;
  nodes: SavePipelineNodePayload[];
}

export interface PipelineGraphVersionDto {
  id: string;
  versionNumber: number;
  graphHash: string;
  note?: string | null;
  createdAtUtc: string;
  snapshot: PipelineGraphDetails;
}

export interface PipelineGraphVersionsResponse {
  activeVersionId?: string | null;
  draft?: SavePipelineGraphPayload | null;
  versions: PipelineGraphVersionDto[];
}

export interface CompileResult {
  success: boolean;
  compiledTypes?: string[];
  error?: string;
}

export interface ScriptVersionDto {
  id: string;
  versionNumber: number;
  contentHash: string;
  note?: string | null;
  createdAtUtc: string;
  sourceCode: string;
}

export interface ScriptSourceSummary {
  id: string;
  scriptName: string;
  description: string;
  enabled: boolean;
  activeVersionId?: string | null;
  activeVersionNumber?: number | null;
  lastCompileError?: string | null;
  updatedAtUtc: string;
  hasDraftChanges: boolean;
}

export interface ScriptSourceDetails {
  id: string;
  scriptName: string;
  description: string;
  enabled: boolean;
  draftCode: string;
  activeVersionId?: string | null;
  activeVersionNumber?: number | null;
  lastCompileError?: string | null;
  updatedAtUtc: string;
  versions: ScriptVersionDto[];
}

export interface PublishScriptResponse {
  success: boolean;
  version?: ScriptVersionDto | null;
  compiledTypes?: string[];
  fromCache?: boolean;
  error?: string | null;
}

export interface DbTable {
  name: string;
  columns: string[];
  rows: Record<string, unknown>[];
}

export interface DebugInfo {
  isDebug: boolean;
}

export interface ServerSetting {
  key: string;
  value: string | null;
  updatedAtUtc?: string | null;
}

export interface StatusAddress {
  address: string;
  prefixLength: number;
  family: string;
  scope: 'public' | 'private' | 'link-local' | 'loopback' | string;
}

export interface StatusInterface {
  name: string;
  description: string;
  type: string;
  status: string;
  category: 'primary' | 'virtual' | 'loopback' | string;
  isVirtual: boolean;
  addresses: StatusAddress[];
}

export interface DnsClientDto {
  id: string;
  name: string;
  description: string;
  enabled: boolean;
  allowSniProxyAccess: boolean;
  tokens: string[];
  domains: string[];
  allowedCidrs: string[];
  tags: string[];
  updatedAtUtc: string;
  lastSeenUtc?: string | null;
  lastSeenIp?: string | null;
  lastMatchedBy?: string | null;
  queriesCount: number;
}

export interface UpsertDnsClientRequest {
  name: string;
  description?: string;
  enabled: boolean;
  allowSniProxyAccess: boolean;
  tokens: string[];
  domains: string[];
  allowedCidrs: string[];
  tags: string[];
}

export interface DnsClientSettingsDto {
  baseDomains: string[];
}

export interface SniRouteDto {
  id: string;
  name: string;
  enabled: boolean;
  priority: number;
  pattern: string;
  protocols: string[];
  target?: string | null;
  mode: 'direct' | 'socks5' | 'kestrel' | 'drop' | string;
  proxyProtocol: 'none' | 'v1' | 'v2' | string;
  outboundBind?: string | null;
  connectTimeoutSecs: number;
  idleTimeoutSecs: number;
  updatedAtUtc: string;
  requireAuth?: boolean;
  domainListId?: string | null;
  domainListName?: string | null;
}

export interface UpsertSniRouteRequest {
  name: string;
  enabled: boolean;
  priority: number;
  pattern: string;
  protocols: string[];
  target?: string | null;
  mode: string;
  proxyProtocol: string;
  outboundBind?: string | null;
  connectTimeoutSecs: number;
  idleTimeoutSecs: number;
  requireAuth?: boolean;
  domainListId?: string | null;
}

export interface NetworkTunnelDto {
  id: string;
  name: string;
  enabled: boolean;
  protocol: 'tcp' | 'udp' | 'both' | string;
  listenAddress: string;
  listenPort: number;
  target: string;
  outboundBind?: string | null;
  proxyProtocol: 'none' | 'v1' | 'v2' | string;
  connectTimeoutSecs: number;
  idleTimeoutSecs: number;
  tcpNoDelay: boolean;
  tcpKeepAlive: boolean;
  updatedAtUtc: string;
}

export interface UpsertNetworkTunnelRequest {
  name: string;
  enabled: boolean;
  protocol: string;
  listenAddress: string;
  listenPort: number;
  target: string;
  outboundBind?: string | null;
  proxyProtocol: string;
  connectTimeoutSecs: number;
  idleTimeoutSecs: number;
  tcpNoDelay: boolean;
  tcpKeepAlive: boolean;
}

export type ProxyRuleAction = 'block' | 'redirect' | 'modify' | 'inject_js';

export interface ProxyRuleDto {
  id: string;
  name: string;
  enabled: boolean;
  priority: number;
  hostPattern: string;
  pathPattern?: string | null;
  action: ProxyRuleAction | string;
  blockStatus?: number | null;
  blockBody?: string | null;
  redirectUrl?: string | null;
  redirectStatus?: number | null;
  rewritePathFrom?: string | null;
  rewritePathTo?: string | null;
  setRequestHeaders?: Record<string, string> | null;
  removeRequestHeaders?: string[] | null;
  setResponseHeaders?: Record<string, string> | null;
  removeResponseHeaders?: string[] | null;
  injectJsSlugs?: string[] | null;
  injectPosition?: string | null;
  stripCsp: boolean;
  replaceBodyFind?: string | null;
  replaceBodyWith?: string | null;
  replaceBodyEnabled: boolean;
  updatedAtUtc: string;
}

export interface UpsertProxyRuleRequest {
  name: string;
  enabled: boolean;
  priority: number;
  hostPattern: string;
  pathPattern?: string | null;
  action: ProxyRuleAction | string;
  blockStatus?: number | null;
  blockBody?: string | null;
  redirectUrl?: string | null;
  redirectStatus?: number | null;
  rewritePathFrom?: string | null;
  rewritePathTo?: string | null;
  setRequestHeaders?: Record<string, string> | null;
  removeRequestHeaders?: string[] | null;
  setResponseHeaders?: Record<string, string> | null;
  removeResponseHeaders?: string[] | null;
  injectJsSlugs?: string[] | null;
  injectPosition?: string | null;
  stripCsp: boolean;
  replaceBodyFind?: string | null;
  replaceBodyWith?: string | null;
  replaceBodyEnabled: boolean;
}

export interface ProxyJsAssetDto {
  id: string;
  slug: string;
  name: string;
  enabled: boolean;
  content: string;
  contentType: string;
  cacheControl: string;
  inline?: boolean;
  updatedAtUtc: string;
}

export interface UpsertProxyJsAssetRequest {
  slug: string;
  name: string;
  enabled: boolean;
  content: string;
  contentType: string;
  cacheControl: string;
  inline?: boolean;
}

export interface RotoScriptDto {
  id: string;
  name: string;
  enabled: boolean;
  priority: number;
  hostPattern: string;
  pathPattern?: string | null;
  source: string;
  lastCompileError?: string | null;
  updatedAtUtc: string;
}

export interface UpsertRotoScriptRequest {
  name: string;
  enabled: boolean;
  priority: number;
  hostPattern: string;
  pathPattern?: string | null;
  source: string;
  lastCompileError?: string | null;
}

export interface ActiveConnectionDto {
  id: number;
  protocol: string;
  client: string;
  server_name?: string | null;
  rule: string;
  target: string;
  bytes_tx: number;
  bytes_rx: number;
  started_unix_ms: number;
  duration_ms: number;
  throttled: boolean;
}

export interface IngressSettingsDto {
  enabled: boolean;
  httpListen: string;
  tlsListen: string;
  quicListen: string;
  emptySniAction: 'drop' | 'kestrel' | 'upstream' | string;
  emptySniTarget?: string | null;
  defaultPolicy: 'dynamic_sni' | 'kestrel' | 'drop' | 'upstream' | string;
  defaultTarget?: string | null;
  resolverMode: 'cloudflare_dot' | 'google_dot' | 'custom_udp' | string;
  resolverServers: string[];
  resolverIpv6: boolean;
  handshakeTimeoutMs: number;
  altTlsListen?: string | null;
  altQuicListen?: string | null;
  defaultDynamicRequireAuth?: boolean;
  ipv4Subnet?: string | null;
  ipv4HmacAuth?: boolean;
  ipv6HmacPrefix?: string | null;
  ipv6IidTopFixedBits?: number;
  ipv6IidTopFixedValue?: string;
  ipv6IidBottomFixedBits?: number;
  ipv6IidBottomFixedValue?: string;
  ipv6HmacSecret?: string | null;
  ipv6WindowSecs?: number;
  ipv4CgnatPrefixLen?: number;
  slidingExtendSecs?: number;
  maxAllowedEntries?: number;
  altPortGrantsAuth?: boolean;
  mitmEnabled: boolean;
  mitmLeafKeyAlgorithm: 'ecdsa_p256' | 'ecdsa_p384' | 'rsa_2048';
  mitmMinTlsVersion: 'tls12' | 'tls13';
  mitmEnablePostQuantumKex: boolean;
  mitmEgressBrowserProfile: 'default' | 'chrome' | 'firefox' | 'safari';
  mitmLeafTtlDays: number;
  mitmLeafCacheCapacity: number;
  mitmMirrorDomainSuffix: string | null;
  mitmEchEnabled: boolean;
  mitmEchPublicName: string | null;
  mitmEchConfigListBase64: string | null;
  mitmEchClientEnabled: boolean;
  mitmEchFallbackAddress: string | null;
}

export interface IngressCaInfo {
  hasCa: boolean;
  subject: string | null;
  algorithm: string | null;
  fingerprintSha256: string | null;
  notBeforeUtc: string | null;
  notAfterUtc: string | null;
}

export interface ReissueIngressCaRequest {
  algorithm?: 'ecdsa_p256' | 'ecdsa_p384' | 'rsa_2048';
  commonName?: string;
  validityDays?: number;
}

export interface GeneratedEchKeyDto {
  config_id: number;
  public_name: string;
  ech_config_base64: string;
  ech_config_list_base64: string;
  private_key_base64: string;
}

export interface IngressStatusDto {
  nativeLibraryLoaded: boolean;
  engineRunning: boolean;
  lastError?: string | null;
  kestrelHttpEndpoint: string;
  kestrelHttpsEndpoint: string;
  stats: {
    activeTcpConns: number;
    totalTcpConns: number;
    activeUdpSessions: number;
    totalUdpSessions: number;
    activeTunnels: number;
    routeDrops: number;
    bytesTx: number;
    bytesRx: number;
    droppedEvents?: number;
  };
  recentEvents: {
    protocol: string;
    client: string;
    serverName?: string | null;
    hasEch?: boolean;
    target: string;
    rule: string;
    status: string;
    timestampUtc: string;
  }[];
}

export interface ServiceStatus {
  version: string;
  commit: string | null;
  startedAtUtc: string;
  uptimeSeconds: number;
  interfaces: StatusInterface[];
  utcTime: string;
}

export interface MetricsSampleDto {
  timestampUtc: string;
  cpuPercent: number;
  memoryWorkingSetMb: number;
  memoryManagedMb: number;
  dnsQps: number;
  dnsBlockedQps: number;
  dnsTotalQueries: number;
  dnsBlockedQueries: number;
  ingressTxBytesPerSec: number;
  ingressRxBytesPerSec: number;
  ingressActiveTcp: number;
  ingressActiveUdp: number;
  ingressTotalBytesTx: number;
  ingressTotalBytesRx: number;
  ingressDrops: number;
}

export interface MetricsOverviewDto {
  processorCount: number;
  current: MetricsSampleDto;
  history: MetricsSampleDto[];
}

export interface LogEntry {
  id: number;
  timestampUtc: string;
  level: string;
  category: string;
  eventId: number;
  message: string;
  exception?: string | null;
}

export interface LogsResponse {
  capacity: number;
  totalCount: number;
  latestId: number;
  entries: LogEntry[];
}

export interface DnsQueryLogEntry {
  id: number;
  timestampUtc: string;
  protocol: string;
  clientIp: string;
  clientName?: string | null;
  requestHost?: string | null;
  domain: string;
  queryType: string;
  responseCode: string;
  status: string;
  rule?: string | null;
  elapsedMs: number;
  answers: string[];
}

export interface DnsQueryLogsResponse {
  capacity: number;
  totalCount: number;
  latestId: number;
  totalQueries: number;
  blockedQueries: number;
  cachedQueries: number;
  avgElapsedMs: number;
  entries: DnsQueryLogEntry[];
}

export interface AcmeSettings {
  enabled: boolean;
  environment: 'production' | 'staging' | string;
  challengeType: 'http-01' | 'dns-01' | string;
  email: string | null;
  targetMode: 'auto' | 'manual' | string;
  manualIdentifiers: string[];
}

export interface TlsCertificateItem {
  id: string;
  domain: string;
  format: 'pem' | 'pfx' | string;
  issuedAtUtc: string;
  expiresAtUtc: string;
  challengeType: string;
  environment: string;
  autoRenew: boolean;
  isAdminCertificate: boolean;
  algorithm: string;
  thumbprint: string;
  subjectAlternativeNames: string[];
}

export interface CertificatesOverview {
  adminCertificateId: string | null;
  certificates: TlsCertificateItem[];
  detectedPublicIps: string[];
  acme: AcmeSettings;
  lastAcmeAttemptUtc: string | null;
  lastAcmeError: string | null;
}

export interface IssueCertificateRequest {
  domain: string | null;
  environment: string;
  challengeType: string;
  email: string | null;
  autoRenew: boolean;
  setAsAdmin: boolean;
}

export interface ImportCertificateRequest {
  domain: string;
  pem: string;
  password?: string | null;
  setAsAdmin: boolean;
}

export interface AuthStatus {
  configured: boolean;
  authenticated: boolean;
}

export interface UpdateAcmeSettingsRequest {
  enabled: boolean;
  environment: string;
  challengeType: string;
  email: string | null;
  targetMode: string;
  manualIdentifiers: string[];
}

async function requestJson<T>(url: string, init?: RequestInit): Promise<T> {
  const response = await fetch(url, init);
  if (response.status === 401 && !url.startsWith('/api/auth/')) {
    window.dispatchEvent(new Event('mendako:unauthorized'));
  }
  if (!response.ok) {
    let message = `HTTP ${response.status} on ${url}`;
    try {
      const body = (await response.json()) as { error?: string };
      if (body?.error) {
        message = body.error;
      }
    } catch {
      // Ignore non-JSON error body
    }
    throw new Error(message);
  }
  return (await response.json()) as T;
}

export interface IpLookupAsnDto {
  asn?: number | null;
  org?: string | null;
  route?: string | null;
  description?: string | null;
  type?: string | null;
  domain?: string | null;
  country?: string | null;
  rir?: string | null;
}

export interface IpLookupCompanyDto {
  name?: string | null;
  domain?: string | null;
  type?: string | null;
  network?: string | null;
  netname?: string | null;
}

export interface IpLookupDatacenterDto {
  name?: string | null;
  domain?: string | null;
  network?: string | null;
}

export interface IpLookupLocationDto {
  continent?: string | null;
  country?: string | null;
  countryCode?: string | null;
  state?: string | null;
  city?: string | null;
  timezone?: string | null;
  utcOffset?: string | null;
  latitude?: number | null;
  longitude?: number | null;
  isEuMember: boolean;
}

export interface IpLookupInfoDto {
  ip: string;
  isPrivateOrLoopback: boolean;
  rir?: string | null;
  hostname?: string | null;
  isBogon: boolean;
  isMobile: boolean;
  isSatellite: boolean;
  isAnycast: boolean;
  isCrawler: boolean;
  isDatacenter: boolean;
  isTor: boolean;
  isProxy: boolean;
  isVpn: boolean;
  isAbuser: boolean;
  asn?: IpLookupAsnDto | null;
  company?: IpLookupCompanyDto | null;
  datacenter?: IpLookupDatacenterDto | null;
  location?: IpLookupLocationDto | null;
  source: string;
  error?: string | null;
}

export const api = {
  getAuthStatus: () => requestJson<AuthStatus>('/api/auth/status'),
  getPublicFrontendSettings: () =>
    requestJson<{
      frontSettings?: string | null;
      accentTheme?: string | null;
      customAccentColor?: string | null;
    }>('/api/auth/frontend-settings'),
  setupPassword: (password: string) =>
    requestJson<AuthStatus>('/api/auth/setup', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ password }),
    }),
  login: (password: string) =>
    requestJson<AuthStatus>('/api/auth/login', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ password }),
    }),
  logout: () =>
    requestJson<AuthStatus>('/api/auth/logout', {
      method: 'POST',
    }),
  changePassword: (currentPassword: string, newPassword: string) =>
    requestJson<AuthStatus>('/api/auth/change-password', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ currentPassword, newPassword }),
    }),
  getStatus: () => requestJson<ServiceStatus>('/api/status'),
  getPipeline: (graph = 'dns') =>
    requestJson<PipelineGraphDetails>(`/api/pipeline?graph=${encodeURIComponent(graph)}`),
  savePipeline: (payload: SavePipelineGraphPayload, graph = 'dns', note?: string) => {
    const qs = new URLSearchParams({ graph });
    if (note?.trim()) qs.set('note', note.trim());
    return requestJson<PipelineGraphDetails>(`/api/pipeline?${qs.toString()}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    });
  },
  getPipelineVersions: (graph = 'dns') =>
    requestJson<PipelineGraphVersionsResponse>(
      `/api/pipeline/versions?graph=${encodeURIComponent(graph)}`,
    ),
  savePipelineDraft: (payload: SavePipelineGraphPayload, graph = 'dns') =>
    requestJson<{ saved: boolean }>(
      `/api/pipeline/draft?graph=${encodeURIComponent(graph)}`,
      {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
      },
    ),
  clearPipelineDraft: async (graph = 'dns'): Promise<void> => {
    const response = await fetch(`/api/pipeline/draft?graph=${encodeURIComponent(graph)}`, {
      method: 'DELETE',
    });
    if (response.status === 401) {
      window.dispatchEvent(new Event('mendako:unauthorized'));
    }
  },
  rollbackPipelineVersion: (versionId: string, graph = 'dns') =>
    requestJson<PipelineGraphDetails>(
      `/api/pipeline/versions/${encodeURIComponent(versionId)}/rollback?graph=${encodeURIComponent(graph)}`,
      { method: 'POST' },
    ),
  updateLivePipelineProperty: (nodeId: string, key: string, value: string, graph = 'dns') =>
    requestJson<PipelineGraphDetails>(
      `/api/pipeline/live-property?graph=${encodeURIComponent(graph)}`,
      {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ nodeId, key, value, graph }),
      },
    ),
  invokeNodeAction: (nodeId: string, action: string, graph = 'dns') =>
    requestJson<PipelineGraphDetails>(
      `/api/pipeline/action?graph=${encodeURIComponent(graph)}`,
      {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ nodeId, action, graph }),
      },
    ),
  getScripts: () => requestJson<string[]>('/api/scripts'),
  getScriptCatalog: () => requestJson<ScriptDescriptor[]>('/api/scripts/catalog'),
  getScriptSources: () => requestJson<ScriptSourceSummary[]>('/api/scripts/sources'),
  getScriptSource: (id: string) =>
    requestJson<ScriptSourceDetails>(`/api/scripts/sources/${encodeURIComponent(id)}`),
  createScriptSource: (payload: { scriptName: string; description?: string; sourceCode?: string }) =>
    requestJson<ScriptSourceDetails>('/api/scripts/sources', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  updateScriptDraft: (
    id: string,
    payload: { scriptName?: string; description?: string; draftCode?: string; enabled?: boolean },
  ) =>
    requestJson<ScriptSourceDetails>(`/api/scripts/sources/${encodeURIComponent(id)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  publishScript: async (
    id: string,
    payload: { code?: string; note?: string },
  ): Promise<PublishScriptResponse> => {
    const response = await fetch(`/api/scripts/sources/${encodeURIComponent(id)}/publish`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    });
    if (response.status === 401) {
      window.dispatchEvent(new Event('mendako:unauthorized'));
    }
    return (await response.json()) as PublishScriptResponse;
  },
  rollbackScriptVersion: async (
    id: string,
    versionId: string,
  ): Promise<PublishScriptResponse> => {
    const response = await fetch(
      `/api/scripts/sources/${encodeURIComponent(id)}/versions/${encodeURIComponent(versionId)}/rollback`,
      { method: 'POST' },
    );
    if (response.status === 401) {
      window.dispatchEvent(new Event('mendako:unauthorized'));
    }
    return (await response.json()) as PublishScriptResponse;
  },
  unloadScriptSource: (id: string) =>
    requestJson<ScriptSourceDetails>(`/api/scripts/sources/${encodeURIComponent(id)}/unload`, {
      method: 'POST',
    }),
  deleteScriptSource: async (id: string): Promise<void> => {
    const response = await fetch(`/api/scripts/sources/${encodeURIComponent(id)}`, {
      method: 'DELETE',
    });
    if (response.status === 401) {
      window.dispatchEvent(new Event('mendako:unauthorized'));
    }
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE script source`);
    }
  },
  getDebugInfo: () => requestJson<DebugInfo>('/api/debug/info'),
  getDebugDb: () => requestJson<{ tables: DbTable[] }>('/api/debug/db'),
  getServerSettings: () => requestJson<ServerSetting[]>('/api/settings'),
  getServerSetting: (key: string) =>
    requestJson<ServerSetting>(`/api/settings/${encodeURIComponent(key)}/get`),
  setServerSetting: (key: string, value: string) =>
    requestJson<ServerSetting>(`/api/settings/${encodeURIComponent(key)}/set`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ value }),
    }),
  getLogs: (params?: {
    limit?: number;
    level?: string;
    search?: string;
    afterId?: number;
  }) => {
    const qs = new URLSearchParams();
    if (params?.limit !== undefined) qs.set('limit', String(params.limit));
    if (params?.level) qs.set('level', params.level);
    if (params?.search) qs.set('search', params.search);
    if (params?.afterId !== undefined) qs.set('afterId', String(params.afterId));
    const query = qs.toString();
    return requestJson<LogsResponse>(`/api/logs${query ? `?${query}` : ''}`);
  },
  clearLogs: async (): Promise<void> => {
    const response = await fetch('/api/logs/clear', { method: 'POST' });
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on /api/logs/clear`);
    }
  },
  compileScript: async (code: string): Promise<CompileResult> => {
    const response = await fetch('/api/scripts/compile', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ code }),
    });
    if (response.status === 401) {
      window.dispatchEvent(new Event('mendako:unauthorized'));
    }
    return (await response.json()) as CompileResult;
  },
  reloadDns: () =>
    requestJson<{ reloaded: boolean }>('/api/settings/dns/reload', {
      method: 'POST',
    }),
  getCertificates: () => requestJson<CertificatesOverview>('/api/certificates'),
  setAdminCertificate: (certificateId: string) =>
    requestJson<CertificatesOverview>('/api/certificates/admin', {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ certificateId }),
    }),
  saveAcmeConfig: (payload: UpdateAcmeSettingsRequest) =>
    requestJson<CertificatesOverview>('/api/certificates/acme/config', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  issueAcmeCertificate: (payload: IssueCertificateRequest) =>
    requestJson<CertificatesOverview>('/api/certificates/acme/issue', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  renewCertificate: (id: string) =>
    requestJson<CertificatesOverview>(`/api/certificates/${encodeURIComponent(id)}/renew`, {
      method: 'POST',
    }),
  importCertificate: (payload: ImportCertificateRequest) =>
    requestJson<CertificatesOverview>('/api/certificates/import', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  deleteCertificate: (id: string) =>
    requestJson<CertificatesOverview>(`/api/certificates/${encodeURIComponent(id)}`, {
      method: 'DELETE',
    }),
  restartHost: () =>
    requestJson<{ restarting: boolean }>('/api/system/restart', {
      method: 'POST',
    }),
  resetDatabase: () =>
    requestJson<{ reset: boolean; restarting: boolean }>('/api/system/reset', {
      method: 'POST',
    }),
  getDnsZones: () => requestJson<DnsZoneDto[]>('/api/dns-zones'),
  createDnsZone: (payload: UpsertDnsZoneRequest) =>
    requestJson<DnsZoneDto>('/api/dns-zones', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  updateDnsZone: (zoneId: string, payload: UpsertDnsZoneRequest) =>
    requestJson<DnsZoneDto>(`/api/dns-zones/${encodeURIComponent(zoneId)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  deleteDnsZone: async (zoneId: string): Promise<void> => {
    const response = await fetch(`/api/dns-zones/${encodeURIComponent(zoneId)}`, {
      method: 'DELETE',
    });
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/dns-zones/${zoneId}`);
    }
  },
  addDnsRecord: (zoneId: string, payload: UpsertDnsRecordRequest) =>
    requestJson<DnsRecordDto>(`/api/dns-zones/${encodeURIComponent(zoneId)}/records`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  updateDnsRecord: (zoneId: string, recordId: string, payload: UpsertDnsRecordRequest) =>
    requestJson<DnsRecordDto>(
      `/api/dns-zones/${encodeURIComponent(zoneId)}/records/${encodeURIComponent(recordId)}`,
      {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
      },
    ),
  deleteDnsRecord: async (zoneId: string, recordId: string): Promise<void> => {
    const response = await fetch(
      `/api/dns-zones/${encodeURIComponent(zoneId)}/records/${encodeURIComponent(recordId)}`,
      { method: 'DELETE' },
    );
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/dns-zones/${zoneId}/records/${recordId}`);
    }
  },
  getDomainLists: () => requestJson<DomainListDto[]>('/api/domain-lists'),
  createDomainList: (payload: UpsertDomainListRequest) =>
    requestJson<DomainListDto>('/api/domain-lists', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  updateDomainList: (listId: string, payload: UpsertDomainListRequest) =>
    requestJson<DomainListDto>(`/api/domain-lists/${encodeURIComponent(listId)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  deleteDomainList: async (listId: string): Promise<void> => {
    const response = await fetch(`/api/domain-lists/${encodeURIComponent(listId)}`, {
      method: 'DELETE',
    });
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/domain-lists/${listId}`);
    }
  },
  refreshDomainList: (listId: string) =>
    requestJson<DomainListDto>(`/api/domain-lists/${encodeURIComponent(listId)}/refresh`, {
      method: 'POST',
    }),
  refreshAllDomainLists: () =>
    requestJson<DomainListDto[]>('/api/domain-lists/refresh-all', {
      method: 'POST',
    }),
  testDomainList: (listId: string, domain: string) =>
    requestJson<DomainListTestResult>(
      `/api/domain-lists/${encodeURIComponent(listId)}/test?domain=${encodeURIComponent(domain)}`,
    ),
  getIpLists: () => requestJson<IpListDto[]>('/api/ip-lists'),
  createIpList: (payload: UpsertIpListRequest) =>
    requestJson<IpListDto>('/api/ip-lists', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  updateIpList: (listId: string, payload: UpsertIpListRequest) =>
    requestJson<IpListDto>(`/api/ip-lists/${encodeURIComponent(listId)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  deleteIpList: async (listId: string): Promise<void> => {
    const response = await fetch(`/api/ip-lists/${encodeURIComponent(listId)}`, {
      method: 'DELETE',
    });
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/ip-lists/${listId}`);
    }
  },
  refreshIpList: (listId: string) =>
    requestJson<IpListDto>(`/api/ip-lists/${encodeURIComponent(listId)}/refresh`, {
      method: 'POST',
    }),
  refreshAllIpLists: () =>
    requestJson<IpListDto[]>('/api/ip-lists/refresh-all', {
      method: 'POST',
    }),
  testIpList: (listId: string, ip: string) =>
    requestJson<IpListTestResult>(
      `/api/ip-lists/${encodeURIComponent(listId)}/test?ip=${encodeURIComponent(ip)}`,
    ),
  getJobs: () => requestJson<ScheduledJobDto[]>('/api/jobs'),
  getJobScripts: () => requestJson<ScheduledScriptDescriptorDto[]>('/api/jobs/scripts'),
  createJob: (payload: UpsertScheduledJobRequest) =>
    requestJson<ScheduledJobDto>('/api/jobs', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  updateJob: (jobId: string, payload: UpsertScheduledJobRequest) =>
    requestJson<ScheduledJobDto>(`/api/jobs/${encodeURIComponent(jobId)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  deleteJob: async (jobId: string): Promise<void> => {
    const response = await fetch(`/api/jobs/${encodeURIComponent(jobId)}`, {
      method: 'DELETE',
    });
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/jobs/${jobId}`);
    }
  },
  runJobNow: (jobId: string) =>
    requestJson<{ started: boolean }>(`/api/jobs/${encodeURIComponent(jobId)}/run`, {
      method: 'POST',
    }),
  getIngressStatus: () => requestJson<IngressStatusDto>('/api/ingress/status'),
  reloadIngress: () =>
    requestJson<IngressStatusDto>('/api/ingress/reload', { method: 'POST' }),
  getIngressSettings: () => requestJson<IngressSettingsDto>('/api/ingress/settings'),
  updateIngressSettings: (payload: IngressSettingsDto) =>
    requestJson<IngressSettingsDto>('/api/ingress/settings', {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  getIngressCa: () => requestJson<IngressCaInfo>('/api/ingress/ca'),
  reissueIngressCa: (payload: ReissueIngressCaRequest) =>
    requestJson<IngressCaInfo>('/api/ingress/ca/reissue', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  generateEchKey: (publicName?: string, configId?: number) =>
    requestJson<GeneratedEchKeyDto>('/api/ingress/ech/generate', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ publicName, configId }),
    }),
  downloadIngressCaCert: async (): Promise<void> => {
    const response = await fetch('/api/ingress/ca/cert');
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on GET /api/ingress/ca/cert`);
    }
    const blob = await response.blob();
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = 'mendako-ca.pem';
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
  },
  getSniRoutes: () => requestJson<SniRouteDto[]>('/api/ingress/routes'),
  createSniRoute: (payload: UpsertSniRouteRequest) =>
    requestJson<SniRouteDto>('/api/ingress/routes', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  updateSniRoute: (routeId: string, payload: UpsertSniRouteRequest) =>
    requestJson<SniRouteDto>(`/api/ingress/routes/${encodeURIComponent(routeId)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  deleteSniRoute: async (routeId: string): Promise<void> => {
    const response = await fetch(`/api/ingress/routes/${encodeURIComponent(routeId)}`, {
      method: 'DELETE',
    });
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/ingress/routes/${routeId}`);
    }
  },
  getNetworkTunnels: () => requestJson<NetworkTunnelDto[]>('/api/ingress/tunnels'),
  createNetworkTunnel: (payload: UpsertNetworkTunnelRequest) =>
    requestJson<NetworkTunnelDto>('/api/ingress/tunnels', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  updateNetworkTunnel: (tunnelId: string, payload: UpsertNetworkTunnelRequest) =>
    requestJson<NetworkTunnelDto>(`/api/ingress/tunnels/${encodeURIComponent(tunnelId)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  deleteNetworkTunnel: async (tunnelId: string): Promise<void> => {
    const response = await fetch(`/api/ingress/tunnels/${encodeURIComponent(tunnelId)}`, {
      method: 'DELETE',
    });
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/ingress/tunnels/${tunnelId}`);
    }
  },
  getProxyRules: () => requestJson<ProxyRuleDto[]>('/api/ingress/rules'),
  createProxyRule: (req: UpsertProxyRuleRequest) =>
    requestJson<ProxyRuleDto>('/api/ingress/rules', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(req),
    }),
  updateProxyRule: (id: string, req: UpsertProxyRuleRequest) =>
    requestJson<ProxyRuleDto>(`/api/ingress/rules/${encodeURIComponent(id)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(req),
    }),
  deleteProxyRule: async (id: string): Promise<void> => {
    const response = await fetch(`/api/ingress/rules/${encodeURIComponent(id)}`, {
      method: 'DELETE',
    });
    if (response.status === 401) {
      window.dispatchEvent(new Event('mendako:unauthorized'));
    }
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/ingress/rules/${id}`);
    }
  },
  getJsAssets: () => requestJson<ProxyJsAssetDto[]>('/api/ingress/js-assets'),
  createJsAsset: (req: UpsertProxyJsAssetRequest) =>
    requestJson<ProxyJsAssetDto>('/api/ingress/js-assets', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(req),
    }),
  updateJsAsset: (id: string, req: UpsertProxyJsAssetRequest) =>
    requestJson<ProxyJsAssetDto>(`/api/ingress/js-assets/${encodeURIComponent(id)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(req),
    }),
  importJsAssetFromUrl: (req: {
    url: string;
    expectedSha256?: string | null;
    slug?: string | null;
    name?: string | null;
    inline?: boolean;
  }) =>
    requestJson<{
      asset: ProxyJsAssetDto;
      sha256: string;
      sourceUrl: string;
      bytes: number;
    }>('/api/ingress/js-assets/import-url', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(req),
    }),
  deleteJsAsset: async (id: string): Promise<void> => {
    const response = await fetch(`/api/ingress/js-assets/${encodeURIComponent(id)}`, {
      method: 'DELETE',
    });
    if (response.status === 401) {
      window.dispatchEvent(new Event('mendako:unauthorized'));
    }
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/ingress/js-assets/${id}`);
    }
  },
  getRotoScripts: () => requestJson<RotoScriptDto[]>('/api/ingress/roto-scripts'),
  createRotoScript: (req: UpsertRotoScriptRequest) =>
    requestJson<RotoScriptDto>('/api/ingress/roto-scripts', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(req),
    }),
  updateRotoScript: (id: string, req: UpsertRotoScriptRequest) =>
    requestJson<RotoScriptDto>(`/api/ingress/roto-scripts/${encodeURIComponent(id)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(req),
    }),
  deleteRotoScript: async (id: string): Promise<void> => {
    const response = await fetch(`/api/ingress/roto-scripts/${encodeURIComponent(id)}`, {
      method: 'DELETE',
    });
    if (response.status === 401) {
      window.dispatchEvent(new Event('mendako:unauthorized'));
    }
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/ingress/roto-scripts/${id}`);
    }
  },
  getRotoCompileErrors: () =>
    requestJson<Record<string, string>>('/api/ingress/roto-scripts/errors'),
  getActiveConnections: () =>
    requestJson<ActiveConnectionDto[]>('/api/ingress/connections'),
  killActiveConnection: async (connId: number): Promise<void> => {
    const response = await fetch(`/api/ingress/connections/${encodeURIComponent(connId)}`, {
      method: 'DELETE',
    });
    if (response.status === 401) {
      window.dispatchEvent(new Event('mendako:unauthorized'));
    }
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/ingress/connections/${connId}`);
    }
  },
  setConnectionDegradation: async (
    connId: number,
    profile: {
      bandwidth_kbps?: number;
      latency_ms?: number;
      jitter_ms?: number;
      loss_pct?: number;
      stall_after_bytes?: number;
    },
  ): Promise<void> => {
    const response = await fetch(
      `/api/ingress/connections/${encodeURIComponent(connId)}/degradation`,
      {
        method: 'PATCH',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(profile),
      },
    );
    if (response.status === 401) {
      window.dispatchEvent(new Event('mendako:unauthorized'));
    }
    if (!response.ok) {
      throw new Error(
        `HTTP ${response.status} on PATCH /api/ingress/connections/${connId}/degradation`,
      );
    }
  },
  getDnsClients: () => requestJson<DnsClientDto[]>('/api/clients'),
  createDnsClient: (payload: UpsertDnsClientRequest) =>
    requestJson<DnsClientDto>('/api/clients', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  updateDnsClient: (clientId: string, payload: UpsertDnsClientRequest) =>
    requestJson<DnsClientDto>(`/api/clients/${encodeURIComponent(clientId)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  deleteDnsClient: async (clientId: string): Promise<void> => {
    const response = await fetch(`/api/clients/${encodeURIComponent(clientId)}`, {
      method: 'DELETE',
    });
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on DELETE /api/clients/${clientId}`);
    }
  },
  generateClientToken: () =>
    requestJson<{ token: string }>('/api/clients/generate-token', {
      method: 'POST',
    }),
  getDnsClientSettings: () => requestJson<DnsClientSettingsDto>('/api/clients/settings'),
  updateDnsClientSettings: (baseDomains: string[]) =>
    requestJson<DnsClientSettingsDto>('/api/clients/settings', {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ baseDomains }),
    }),
  lookupIp: (ip: string) =>
    requestJson<IpLookupInfoDto>(`/api/ip-lookup?ip=${encodeURIComponent(ip)}`),
  getMetrics: () => requestJson<MetricsOverviewDto>('/api/metrics'),
  getDnsLogs: async (params: {
    limit?: number;
    status?: string;
    protocol?: string;
    search?: string;
    afterId?: number;
  } = {}): Promise<DnsQueryLogsResponse> => {
    const query = new URLSearchParams();
    if (params.limit !== undefined) query.set('limit', String(params.limit));
    if (params.status && params.status !== 'all') query.set('status', params.status);
    if (params.protocol && params.protocol !== 'all') query.set('protocol', params.protocol);
    if (params.search) query.set('search', params.search);
    if (params.afterId !== undefined) query.set('afterId', String(params.afterId));
    const qs = query.toString();
    return requestJson<DnsQueryLogsResponse>(`/api/dns-logs${qs ? `?${qs}` : ''}`);
  },
  clearDnsLogs: async (): Promise<void> => {
    const response = await fetch('/api/dns-logs/clear', { method: 'POST' });
    if (response.status === 401) {
      window.dispatchEvent(new Event('mendako:unauthorized'));
    }
    if (!response.ok) {
      throw new Error(`HTTP ${response.status} on POST /api/dns-logs/clear`);
    }
  },
};
