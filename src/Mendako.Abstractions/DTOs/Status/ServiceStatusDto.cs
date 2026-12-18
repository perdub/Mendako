namespace Mendako.DTOs
{
    public sealed record ServiceStatusDto(
        string Version,
        string? Commit,
        DateTime StartedAtUtc,
        double UptimeSeconds,
        IReadOnlyList<StatusInterfaceDto> Interfaces,
        DateTime UtcTime);
}
