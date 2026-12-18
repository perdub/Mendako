namespace Mendako.DTOs
{
    public sealed record AuthStatusDto(
        bool Configured,
        bool Authenticated,
        bool AuthRequired = true,
        string HostMode = "vps");
}
