namespace Mendako.DTOs
{
    public sealed record SettingDto(
        string Key,
        string? Value,
        DateTime? UpdatedAtUtc);
}
