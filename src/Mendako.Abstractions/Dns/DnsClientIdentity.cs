namespace Mendako.Dns
{
    public sealed record DnsClientIdentity(
        Guid Id,
        string Name,
        bool Enabled,
        bool AllowSniProxyAccess,
        IReadOnlyList<string> Tokens,
        IReadOnlyList<string> Domains,
        IReadOnlyList<string> AllowedCidrs,
        IReadOnlyList<string> Tags,
        string MatchedBy,
        string? MatchedKey);
}
