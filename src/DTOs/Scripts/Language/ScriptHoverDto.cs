namespace Mendako.DTOs
{
    public sealed record ScriptHoverDto(
        string Markdown,
        int StartLine,
        int StartColumn,
        int EndLine,
        int EndColumn);
}
