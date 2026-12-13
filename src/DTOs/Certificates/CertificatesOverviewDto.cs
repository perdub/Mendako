namespace Mendako.DTOs
{
    public sealed record CertificatesOverviewDto(
        Guid? AdminCertificateId,
        IReadOnlyList<TlsCertificateDto> Certificates,
        IReadOnlyList<string> DetectedPublicIps,
        AcmeSettingsDto Acme,
        DateTime? LastAcmeAttemptUtc,
        string? LastAcmeError);
}
