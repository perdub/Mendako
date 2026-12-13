namespace Mendako.DTOs
{
    public sealed record PipelineNodeLinkDto(
        string Key,
        string Label,
        Guid? TargetId);
}
