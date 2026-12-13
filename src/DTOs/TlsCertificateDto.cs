namespace Mendako.DTOs
{
    public sealed record TlsCertificateDto(
        Guid Id,
        string Domain,
        string Format,
        DateTime IssuedAtUtc,
        DateTime ExpiresAtUtc,
        string ChallengeType,
        string Environment,
        bool AutoRenew,
        bool IsAdminCertificate,
        string Algorithm,
        string Thumbprint,
        IReadOnlyList<string> SubjectAlternativeNames);
}
