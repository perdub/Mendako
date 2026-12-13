namespace Mendako.DTOs
{
    public sealed record ScriptVersionDto(
        Guid Id,
        int VersionNumber,
        string ContentHash,
        string? Note,
        DateTime CreatedAtUtc,
        string SourceCode);
}
