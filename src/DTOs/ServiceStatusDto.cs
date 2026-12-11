namespace Mendako.DTOs
{
    public sealed record ServiceStatusDto(
        string Service,
        string Status,
        IReadOnlyList<string> Transports,
        int PipelineNodeCount,
        int DiscoveredScriptCount,
        DateTime UtcTime);
}
