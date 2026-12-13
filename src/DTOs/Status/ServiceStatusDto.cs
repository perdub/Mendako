namespace Mendako.DTOs
{
    public sealed record ServiceStatusDto(
        string Service,
        string Status,
        string Version,
        string? Commit,
        DateTime StartedAtUtc,
        double UptimeSeconds,
        IReadOnlyList<string> Transports,
        int PipelineNodeCount,
        int DiscoveredScriptCount,
        IReadOnlyList<StatusInterfaceDto> Interfaces,
        DateTime UtcTime);
}
