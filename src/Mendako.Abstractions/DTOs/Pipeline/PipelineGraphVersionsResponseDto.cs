namespace Mendako.DTOs
{
    public sealed record PipelineGraphVersionsResponseDto(
        Guid? ActiveVersionId,
        SavePipelineGraphRequest? Draft,
        IReadOnlyList<PipelineGraphVersionDto> Versions);
}
