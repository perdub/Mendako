namespace Mendako.DTOs
{
    public sealed record PipelineNodeActionDto(
        string Name,
        string Label,
        string? Description = null,
        bool Confirm = false);
}
