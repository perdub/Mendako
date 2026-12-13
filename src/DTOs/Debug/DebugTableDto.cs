namespace Mendako.DTOs
{
    public sealed record DebugTableDto(
        string Name,
        IReadOnlyList<string> Columns,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows);
}
