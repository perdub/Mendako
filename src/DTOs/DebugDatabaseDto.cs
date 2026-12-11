namespace Mendako.DTOs
{
    public sealed record DebugDatabaseDto(IReadOnlyList<DebugTableDto> Tables);
}
