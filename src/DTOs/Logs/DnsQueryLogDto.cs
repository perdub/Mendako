namespace Mendako.DTOs
{
    public sealed record DnsQueryLogEntryDto(
        long Id,
        DateTime TimestampUtc,
        string Protocol,
        string ClientIp,
        string? ClientName,
        string? RequestHost,
        string Domain,
        string QueryType,
        string ResponseCode,
        string Status,
        string? Rule,
        double ElapsedMs,
        IReadOnlyList<string> Answers);
}
