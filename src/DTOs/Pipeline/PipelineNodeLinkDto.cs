namespace Mendako.DTOs
{
    public sealed record PipelineNodeLinkDto(
        string Key,
        string Label,
        Guid? TargetId,
        bool IsCollection = false,
        IReadOnlyList<Guid?>? TargetIds = null);
}
