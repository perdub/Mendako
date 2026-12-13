namespace Mendako.DTOs
{
    public sealed record ScriptCompletionItemDto(
        string Label,
        string Kind,
        string InsertText,
        string? Detail,
        string SortText,
        string FilterText);
}
