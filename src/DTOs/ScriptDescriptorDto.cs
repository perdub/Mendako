namespace Mendako.DTOs
{
    public sealed record ScriptDescriptorDto(
        string FullName,
        string ShortName,
        IReadOnlyList<PipelineNodePropertyDto> Properties,
        IReadOnlyList<PipelineNodeLinkDto> Links);
}
