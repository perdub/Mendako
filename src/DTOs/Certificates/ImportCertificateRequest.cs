namespace Mendako.DTOs
{
    public sealed record ImportCertificateRequest(
        string Domain,
        string Pem,
        string? Password,
        bool SetAsAdmin);
}
