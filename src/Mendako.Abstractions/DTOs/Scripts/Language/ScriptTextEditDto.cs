namespace Mendako.DTOs
{
    public sealed record ScriptTextEditDto(
        int StartLine,
        int StartColumn,
        int EndLine,
        int EndColumn,
        string NewText);
}
