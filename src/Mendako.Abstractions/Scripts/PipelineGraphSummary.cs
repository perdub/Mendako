namespace Mendako.Scripts
{
    public sealed record PipelineGraphSummary(
        Guid Id,
        string Name,
        string ScriptType,
        int NodeCount,
        DateTime UpdatedAtUtc);
}
