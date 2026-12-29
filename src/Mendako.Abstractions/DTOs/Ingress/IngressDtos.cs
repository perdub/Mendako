namespace Mendako.DTOs
{
    public sealed record SniRouteDto(
        Guid Id,
        string Name,
        bool Enabled,
        int Priority,
        string Pattern,
        IReadOnlyList<string> Protocols,
        string? Target,
        string Mode,
        string ProxyProtocol,
        string? OutboundBind,
        int ConnectTimeoutSecs,
        int IdleTimeoutSecs,
        DateTime UpdatedAtUtc,
        bool RequireAuth = false,
        Guid? DomainListId = null,
        string? DomainListName = null);

    public sealed record UpsertSniRouteRequest(
        string Name,
        bool Enabled,
        int Priority,
        string Pattern,
        IReadOnlyList<string>? Protocols,
        string? Target,
        string Mode,
        string ProxyProtocol,
        string? OutboundBind,
        int ConnectTimeoutSecs = 5,
        int IdleTimeoutSecs = 3600,
        bool RequireAuth = false,
        Guid? DomainListId = null);

    public sealed record NetworkTunnelDto(
        Guid Id,
        string Name,
        bool Enabled,
        string Protocol,
        string ListenAddress,
        int ListenPort,
        string Target,
        string? OutboundBind,
        string ProxyProtocol,
        int ConnectTimeoutSecs,
        int IdleTimeoutSecs,
        bool TcpNoDelay,
        bool TcpKeepAlive,
        DateTime UpdatedAtUtc);

    public sealed record UpsertNetworkTunnelRequest(
        string Name,
        bool Enabled,
        string Protocol,
        string ListenAddress,
        int ListenPort,
        string Target,
        string? OutboundBind,
        string ProxyProtocol,
        int ConnectTimeoutSecs = 5,
        int IdleTimeoutSecs = 3600,
        bool TcpNoDelay = true,
        bool TcpKeepAlive = true);

    public sealed record IngressSettingsDto(
        bool Enabled,
        string HttpListen,
        string TlsListen,
        string QuicListen,
        string EmptySniAction,
        string? EmptySniTarget,
        string DefaultPolicy,
        string? DefaultTarget,
        string ResolverMode,
        IReadOnlyList<string> ResolverServers,
        bool ResolverIpv6,
        int HandshakeTimeoutMs,
        string? AltTlsListen = null,
        string? AltQuicListen = null,
        bool DefaultDynamicRequireAuth = true,
        string? Ipv4Subnet = null,
        bool Ipv4HmacAuth = false,
        string? Ipv6HmacPrefix = null,
        int Ipv6IidTopFixedBits = 8,
        string Ipv6IidTopFixedValue = "67",
        int Ipv6IidBottomFixedBits = 8,
        string Ipv6IidBottomFixedValue = "67",
        string? Ipv6HmacSecret = null,
        int Ipv6WindowSecs = 3600,
        int Ipv4CgnatPrefixLen = 32,
        int SlidingExtendSecs = 300,
        int MaxAllowedEntries = 65536,
        bool AltPortGrantsAuth = false,
        bool MitmEnabled = false,
        string MitmLeafKeyAlgorithm = "ecdsa_p256",
        string MitmMinTlsVersion = "tls12",
        bool MitmEnablePostQuantumKex = true,
        string MitmEgressBrowserProfile = "default",
        int MitmLeafTtlDays = 14,
        int MitmLeafCacheCapacity = 4096,
        string? MitmMirrorDomainSuffix = null,
        bool MitmEchEnabled = false,
        string? MitmEchPublicName = null,
        string? MitmEchConfigListBase64 = null,
        bool MitmEchClientEnabled = false,
        string? MitmEchFallbackAddress = null);

    public sealed record UpdateIngressSettingsRequest(
        bool Enabled,
        string HttpListen,
        string TlsListen,
        string QuicListen,
        string EmptySniAction,
        string? EmptySniTarget,
        string DefaultPolicy,
        string? DefaultTarget,
        string ResolverMode,
        IReadOnlyList<string>? ResolverServers,
        bool ResolverIpv6,
        int HandshakeTimeoutMs = 3000,
        string? AltTlsListen = null,
        string? AltQuicListen = null,
        bool DefaultDynamicRequireAuth = true,
        string? Ipv4Subnet = null,
        bool Ipv4HmacAuth = false,
        string? Ipv6HmacPrefix = null,
        int Ipv6IidTopFixedBits = 8,
        string Ipv6IidTopFixedValue = "67",
        int Ipv6IidBottomFixedBits = 8,
        string Ipv6IidBottomFixedValue = "67",
        string? Ipv6HmacSecret = null,
        int Ipv6WindowSecs = 3600,
        int Ipv4CgnatPrefixLen = 32,
        int SlidingExtendSecs = 300,
        int MaxAllowedEntries = 65536,
        bool AltPortGrantsAuth = false,
        bool MitmEnabled = false,
        string MitmLeafKeyAlgorithm = "ecdsa_p256",
        string MitmMinTlsVersion = "tls12",
        bool MitmEnablePostQuantumKex = true,
        string MitmEgressBrowserProfile = "default",
        int MitmLeafTtlDays = 14,
        int MitmLeafCacheCapacity = 4096,
        string? MitmMirrorDomainSuffix = null,
        bool MitmEchEnabled = false,
        string? MitmEchPublicName = null,
        string? MitmEchConfigListBase64 = null,
        bool MitmEchClientEnabled = false,
        string? MitmEchFallbackAddress = null);

    public sealed record IngressCaInfoDto(
        bool HasCa,
        string? Subject,
        string? Algorithm,
        string? FingerprintSha256,
        DateTimeOffset? NotBeforeUtc,
        DateTimeOffset? NotAfterUtc);

    public sealed record ReissueIngressCaRequest(
        string? Algorithm = null,
        string? CommonName = null,
        int ValidityDays = 3650);

    public sealed record GenerateEchKeyRequest(
        string? PublicName = null,
        byte? ConfigId = null);

    public sealed record IngressRuntimeStatsDto(
        ulong ActiveTcpConns,
        ulong TotalTcpConns,
        ulong ActiveUdpSessions,
        ulong TotalUdpSessions,
        ulong ActiveTunnels,
        ulong RouteDrops,
        ulong BytesTx,
        ulong BytesRx,
        ulong DroppedEvents = 0,
        bool MitmReady = false,
        bool CaLoaded = false,
        bool EchKeysLoaded = false,
        bool QuicMitmReady = false,
        ushort QuicMitmPort = 0,
        int LeafCertCacheLen = 0,
        int RotoErrorCount = 0);

    public sealed record IngressTrafficEventDto(
        string Protocol,
        string Client,
        string? ServerName,
        string Target,
        string Rule,
        string Status,
        DateTime TimestampUtc,
        bool HasEch = false);

    public sealed record IngressStatusDto(
        bool NativeLibraryLoaded,
        bool EngineRunning,
        string? LastError,
        string KestrelHttpEndpoint,
        string KestrelHttpsEndpoint,
        IngressRuntimeStatsDto Stats,
        IReadOnlyList<IngressTrafficEventDto> RecentEvents);

    public sealed record ProxyRuleDto(
        string Id,
        string Name,
        bool Enabled,
        int Priority,
        string HostPattern,
        string? PathPattern,
        string Action,
        int? BlockStatus,
        string? BlockBody,
        string? RedirectUrl,
        int? RedirectStatus,
        string? RewritePathFrom,
        string? RewritePathTo,
        Dictionary<string, string>? SetRequestHeaders,
        List<string>? RemoveRequestHeaders,
        Dictionary<string, string>? SetResponseHeaders,
        List<string>? RemoveResponseHeaders,
        List<string>? InjectJsSlugs,
        string? InjectPosition,
        bool StripCsp,
        string? ReplaceBodyFind,
        string? ReplaceBodyWith,
        bool ReplaceBodyEnabled,
        DateTimeOffset UpdatedAtUtc);

    public sealed record UpsertProxyRuleRequest(
        string Name,
        bool Enabled = true,
        int Priority = 100,
        string HostPattern = ".*",
        string? PathPattern = null,
        string Action = "modify",
        int? BlockStatus = null,
        string? BlockBody = null,
        string? RedirectUrl = null,
        int? RedirectStatus = null,
        string? RewritePathFrom = null,
        string? RewritePathTo = null,
        Dictionary<string, string>? SetRequestHeaders = null,
        List<string>? RemoveRequestHeaders = null,
        Dictionary<string, string>? SetResponseHeaders = null,
        List<string>? RemoveResponseHeaders = null,
        List<string>? InjectJsSlugs = null,
        string? InjectPosition = null,
        bool StripCsp = false,
        string? ReplaceBodyFind = null,
        string? ReplaceBodyWith = null,
        bool ReplaceBodyEnabled = false);

    public sealed record ProxyJsAssetDto(
        string Id,
        string Slug,
        string Name,
        bool Enabled,
        string Content,
        string ContentType,
        string CacheControl,
        DateTimeOffset UpdatedAtUtc,
        bool Inline = false);

    public sealed record UpsertProxyJsAssetRequest(
        string Slug,
        string Name,
        bool Enabled = true,
        string Content = "",
        string ContentType = "application/javascript; charset=utf-8",
        string CacheControl = "public, max-age=300",
        bool Inline = false);

    public sealed record ImportJsAssetFromUrlRequest(
        string Url,
        string? ExpectedSha256 = null,
        string? Slug = null,
        string? Name = null,
        bool Inline = false);

    public sealed record ImportJsAssetFromUrlResponse(
        ProxyJsAssetDto Asset,
        string Sha256,
        string SourceUrl,
        int Bytes);

    public sealed record RotoScriptDto(
        string Id,
        string Name,
        bool Enabled,
        int Priority,
        string HostPattern,
        string? PathPattern,
        string Source,
        string? LastCompileError,
        DateTimeOffset UpdatedAtUtc);

    public sealed record UpsertRotoScriptRequest(
        string Name,
        bool Enabled = true,
        int Priority = 100,
        string HostPattern = ".*",
        string? PathPattern = null,
        string Source = "",
        string? LastCompileError = null);
}
