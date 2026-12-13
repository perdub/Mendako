namespace Mendako.DTOs
{
    public sealed record CertificateStatusDto(
        string Source,
        string Subject,
        IReadOnlyList<string> SubjectAlternativeNames,
        string Algorithm,
        string Thumbprint,
        DateTime NotBeforeUtc,
        DateTime NotAfterUtc,
        IReadOnlyList<string> DetectedPublicIps,
        AcmeSettingsDto Acme,
        DateTime? LastAcmeAttemptUtc,
        string? LastAcmeError);
}
