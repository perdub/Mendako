namespace Mendako.DTOs
{
    public sealed record DnsQueryLogsResponseDto(
        int Capacity,
        int TotalCount,
        long LatestId,
        long TotalQueries,
        long BlockedQueries,
        long CachedQueries,
        double AvgElapsedMs,
        IReadOnlyList<DnsQueryLogEntryDto> Entries);
}
