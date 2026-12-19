namespace Mendako.DTOs
{
    public record ScheduledJobDto(
        Guid Id,
        string Name,
        string Description,
        string ScriptName,
        string CronExpression,
        bool Enabled,
        int TimeoutSeconds,
        DateTime? LastRunAtUtc,
        DateTime? NextRunAtUtc,
        long? LastDurationMs,
        string? LastStatus,
        string? LastError,
        int RunCount,
        bool IsRunning,
        DateTime UpdatedAtUtc);

    public record UpsertScheduledJobRequest(
        string Name,
        string? Description,
        string ScriptName,
        string CronExpression,
        bool Enabled = true,
        int TimeoutSeconds = 120);

    public record ScheduledScriptDescriptorDto(
        string FullName,
        string DisplayName,
        string Description,
        string Category);
}
