namespace Mendako.DTOs
{
    public sealed record ScriptSourceSummaryDto(
        Guid Id,
        string ScriptName,
        string Description,
        bool Enabled,
        Guid? ActiveVersionId,
        int? ActiveVersionNumber,
        string? LastCompileError,
        DateTime UpdatedAtUtc,
        bool HasDraftChanges);
}
