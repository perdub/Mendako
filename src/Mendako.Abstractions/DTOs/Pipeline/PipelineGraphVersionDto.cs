namespace Mendako.DTOs
{
    public sealed record PipelineGraphVersionDto(
        Guid Id,
        int VersionNumber,
        string GraphHash,
        string? Note,
        DateTime CreatedAtUtc,
        PipelineGraphDetailsDto Snapshot);
}
