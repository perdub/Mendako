namespace Mendako.DTOs
{
    public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);
}
