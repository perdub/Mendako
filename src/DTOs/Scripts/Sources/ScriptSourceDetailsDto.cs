namespace Mendako.DTOs
{
    public sealed record ScriptSourceDetailsDto(
        Guid Id,
        string ScriptName,
        string Description,
        bool Enabled,
        string DraftCode,
        Guid? ActiveVersionId,
        int? ActiveVersionNumber,
        string? LastCompileError,
        DateTime UpdatedAtUtc,
        IReadOnlyList<ScriptVersionDto> Versions);
}
