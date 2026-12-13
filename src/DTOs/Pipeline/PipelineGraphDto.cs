namespace Mendako.DTOs
{
    public sealed record PipelineGraphDto(
        Guid Id,
        string Name,
        string ScriptType,
        int NodeCount,
        DateTime UpdatedAtUtc);
}
