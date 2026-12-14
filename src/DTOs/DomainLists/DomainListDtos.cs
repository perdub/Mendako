namespace Mendako.DTOs
{
    public sealed record DomainListDto(
        Guid Id,
        string Name,
        string Description,
        bool Enabled,
        bool MatchSubdomains,
        int RefreshIntervalHours,
        bool AutoRefreshEnabled,
        IReadOnlyList<string> Urls,
        IReadOnlyList<string> Domains,
        IReadOnlyList<string> ExcludeDomains,
        IReadOnlyList<Guid> ReferencedListIds,
        int CompiledDomainCount,
        DateTime? LastRefreshedAtUtc,
        string? LastError,
        DateTime UpdatedAtUtc,
        string RawContent = "");

    public sealed record UpsertDomainListRequest(
        string Name,
        string? Description = null,
        bool Enabled = true,
        bool MatchSubdomains = true,
        int RefreshIntervalHours = 4,
        bool AutoRefreshEnabled = true,
        IReadOnlyList<string>? Urls = null,
        IReadOnlyList<string>? Domains = null,
        IReadOnlyList<string>? ExcludeDomains = null,
        IReadOnlyList<Guid>? ReferencedListIds = null,
        string? RawContent = null);

    public sealed record DomainListTestResultDto(
        string Domain,
        bool Matched);
}
