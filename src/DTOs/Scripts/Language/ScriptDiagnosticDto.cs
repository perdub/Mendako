namespace Mendako.DTOs
{
    public sealed record ScriptDiagnosticDto(
        int StartLine,
        int StartColumn,
        int EndLine,
        int EndColumn,
        string Severity,
        string Code,
        string Message);
}
