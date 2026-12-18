namespace Mendako.DTOs
{
    public sealed record LogEntryDto(
        long Id,
        DateTime TimestampUtc,
        string Level,
        string Category,
        int EventId,
        string Message,
        string? Exception);
}
