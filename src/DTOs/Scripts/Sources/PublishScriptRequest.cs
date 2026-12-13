namespace Mendako.DTOs
{
    public sealed record PublishScriptRequest(
        string? Code = null,
        string? Note = null);
}
