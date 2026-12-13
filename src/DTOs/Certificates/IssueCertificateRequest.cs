namespace Mendako.DTOs
{
    public sealed record IssueCertificateRequest(
        string? Domain,
        string Environment,
        string ChallengeType,
        string? Email,
        bool AutoRenew,
        bool SetAsAdmin);
}
