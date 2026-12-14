namespace Mendako.DTOs
{
    public sealed record GraphObjectDto(
        string? VisibleName,
        int X,
        int Y,
        string? Color,
        string? Description = null);
}
