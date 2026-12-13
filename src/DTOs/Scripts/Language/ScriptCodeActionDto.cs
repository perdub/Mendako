namespace Mendako.DTOs
{
    public sealed record ScriptCodeActionDto(
        string Title,
        string Kind,
        bool IsPreferred,
        string? DiagnosticCode,
        IReadOnlyList<ScriptTextEditDto> Edits);
}
