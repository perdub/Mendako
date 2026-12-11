namespace Mendako.DTOs
{
    public sealed record SavePipelineGraphRequest(
        Guid? EnterId,
        IReadOnlyList<SavePipelineNodeDto> Nodes);
}
