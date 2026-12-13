namespace Mendako.DTOs
{
    public sealed record UpdateScriptDraftRequest(
        string? ScriptName = null,
        string? Description = null,
        string? DraftCode = null,
        bool? Enabled = null);
}
