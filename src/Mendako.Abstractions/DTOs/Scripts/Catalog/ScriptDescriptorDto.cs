namespace Mendako.DTOs
{
    public sealed record ScriptDescriptorDto(
        string FullName,
        string ShortName,
        IReadOnlyList<PipelineNodePropertyDto> Properties,
        IReadOnlyList<PipelineNodeLinkDto> Links,
        string? DisplayName = null,
        string? Category = null,
        string? Description = null);
}
