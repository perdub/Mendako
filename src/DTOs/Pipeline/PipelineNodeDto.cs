namespace Mendako.DTOs
{
    public sealed record PipelineNodeDto(
        Guid Id,
        string ScriptFullName,
        bool IsEnter,
        GraphObjectDto GraphObject,
        IReadOnlyList<PipelineNodePropertyDto> Properties,
        IReadOnlyList<PipelineNodeLinkDto> Links);
}
