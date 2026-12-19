namespace Mendako.DTOs
{
    public record IpListDto(
        Guid Id,
        string Name,
        string Description,
        bool Enabled,
        int RefreshIntervalHours,
        bool AutoRefreshEnabled,
        IReadOnlyList<string> Urls,
        IReadOnlyList<string> Entries,
        IReadOnlyList<string> ExcludeEntries,
        IReadOnlyList<Guid> ReferencedListIds,
        IReadOnlyList<string> ReferencedListNames,
        string RawContent,
        int LastEntryCount,
        int RuntimeRangeCount,
        DateTime? LastRefreshedAtUtc,
        string? LastError,
        DateTime UpdatedAtUtc);

    public record UpsertIpListRequest(
        string Name,
        string? Description = null,
        bool Enabled = true,
        int RefreshIntervalHours = 4,
        bool AutoRefreshEnabled = true,
        IReadOnlyList<string>? Urls = null,
        IReadOnlyList<string>? Entries = null,
        IReadOnlyList<string>? ExcludeEntries = null,
        IReadOnlyList<Guid>? ReferencedListIds = null,
        string? RawContent = null);

    public record IpListTestResultDto(string Ip, bool Matched);
}
