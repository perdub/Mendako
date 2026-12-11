namespace Mendako.DTOs
{
    public sealed record PipelineGraphDetailsDto(
        Guid Id,
        string Name,
        string ScriptType,
        string Hash,
        Guid? EnterId,
        IReadOnlyList<PipelineNodeDto> Nodes);
}
