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
        DateTime UpdatedAtUtc);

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
        int IdleTimeoutSecs = 3600);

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
        int HandshakeTimeoutMs);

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
        int HandshakeTimeoutMs = 3000);

    public sealed record IngressRuntimeStatsDto(
        ulong ActiveTcpConns,
        ulong TotalTcpConns,
        ulong ActiveUdpSessions,
        ulong TotalUdpSessions,
        ulong ActiveTunnels,
        ulong RouteDrops,
        ulong BytesTx,
        ulong BytesRx,
        ulong DroppedEvents = 0);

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
}
