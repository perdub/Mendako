namespace Mendako.DTOs
{
    public sealed record CreateScriptSourceRequest(
        string ScriptName,
        string? Description = null,
        string? SourceCode = null);
}
