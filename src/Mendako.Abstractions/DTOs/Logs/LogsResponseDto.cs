namespace Mendako.DTOs
{
    public sealed record LogsResponseDto(
        int Capacity,
        int TotalCount,
        long LatestId,
        IReadOnlyList<LogEntryDto> Entries);
}
