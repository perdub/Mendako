namespace Mendako.DTOs
{
    public sealed record DnsClientDto(
        Guid Id,
        string Name,
        string Description,
        bool Enabled,
        bool AllowSniProxyAccess,
        IReadOnlyList<string> Tokens,
        IReadOnlyList<string> Domains,
        IReadOnlyList<string> AllowedCidrs,
        IReadOnlyList<string> Tags,
        DateTime UpdatedAtUtc,
        DateTime? LastSeenUtc = null,
        string? LastSeenIp = null,
        string? LastMatchedBy = null,
        long QueriesCount = 0);

    public sealed record UpsertDnsClientRequest(
        string Name,
        string? Description,
        bool Enabled,
        bool AllowSniProxyAccess,
        IReadOnlyList<string>? Tokens,
        IReadOnlyList<string>? Domains,
        IReadOnlyList<string>? AllowedCidrs,
        IReadOnlyList<string>? Tags);

    public sealed record DnsClientSettingsDto(
        IReadOnlyList<string> BaseDomains);

    public sealed record UpdateDnsClientSettingsRequest(
        IReadOnlyList<string>? BaseDomains);

    public sealed record GeneratedClientTokenDto(string Token);
}
