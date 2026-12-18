namespace Mendako.DTOs
{
    public sealed record NodeActionRequest(
        Guid? NodeId,
        string Action,
        string? Graph = null);
}
