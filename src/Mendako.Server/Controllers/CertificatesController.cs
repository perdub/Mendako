using Mendako.DTOs;
using Mendako.Models;
using Mendako.Repositories;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/certificates")]
    public class CertificatesController(
        CertificateService certificateService,
        AcmeService acmeService,
        CertificateRepository certificateRepository,
        SettingsRepository settingsRepository,
        ILogger<CertificatesController> logger) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<CertificatesOverviewDto>> GetAll(CancellationToken cancellationToken)
        {
            return Ok(await BuildOverviewAsync(cancellationToken).ConfigureAwait(false));
        }

        [HttpPut("admin")]
        public async Task<ActionResult<CertificatesOverviewDto>> SetAdminCertificate(
            [FromBody] SetAdminCertificateRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                await certificateService.SetAdminCertificateAsync(request.CertificateId, cancellationToken).ConfigureAwait(false);
                return Ok(await BuildOverviewAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (InvalidOperationException ex)
            {
                return NotFound(new { error = ex.Message });
            }
        }

        [HttpPost("acme/config")]
        public async Task<ActionResult<CertificatesOverviewDto>> SaveAcmeConfig(
            [FromBody] UpdateAcmeSettingsRequest request,
            CancellationToken cancellationToken)
        {
            await acmeService.SaveSettingsAsync(request, cancellationToken).ConfigureAwait(false);
            return Ok(await BuildOverviewAsync(cancellationToken).ConfigureAwait(false));
        }

        [HttpPost("acme/issue")]
        public async Task<ActionResult<CertificatesOverviewDto>> IssueAcme(
            [FromBody] IssueCertificateRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                await acmeService.IssueCertificateAsync(certificateService, request, renewCertificateId: null, cancellationToken).ConfigureAwait(false);
                return Ok(await BuildOverviewAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or ArgumentException)
            {
                return BadRequest(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "ACME certificate issuance failed for '{Domain}' ({ChallengeType}, {Environment}).", request.Domain, request.ChallengeType, request.Environment);
                return StatusCode(StatusCodes.Status502BadGateway, new { error = ex.Message });
            }
        }

        [HttpPost("{id:guid}/renew")]
        public async Task<ActionResult<CertificatesOverviewDto>> RenewCertificate(
            Guid id,
            CancellationToken cancellationToken)
        {
            var existing = await certificateRepository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                return NotFound(new { error = $"Certificate '{id}' was not found." });
            }

            try
            {
                var config = await acmeService.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
                await acmeService.IssueCertificateAsync(
                    certificateService,
                    new IssueCertificateRequest(
                        Domain: existing.Domain,
                        Environment: existing.Environment,
                        ChallengeType: existing.ChallengeType,
                        Email: config.Email,
                        AutoRenew: existing.AutoRenew,
                        SetAsAdmin: false),
                    renewCertificateId: existing.Id,
                    cancellationToken).ConfigureAwait(false);

                return Ok(await BuildOverviewAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or ArgumentException)
            {
                return BadRequest(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "ACME certificate renewal failed for '{Domain}' ({ChallengeType}, {Environment}).", existing.Domain, existing.ChallengeType, existing.Environment);
                return StatusCode(StatusCodes.Status502BadGateway, new { error = ex.Message });
            }
        }

        [HttpPost("import")]
        public async Task<ActionResult<CertificatesOverviewDto>> ImportCertificate(
            [FromBody] ImportCertificateRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.Pem))
            {
                return BadRequest(new { error = "Base64 PFX data is required." });
            }

            try
            {
                var collection = CertificateService.LoadX509Collection(
                    request.Pem,
                    "pfx",
                    request.Password,
                    System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.Exportable);

                System.Security.Cryptography.X509Certificates.X509Certificate2? parsed = null;
                foreach (var item in collection)
                {
                    if (item.HasPrivateKey)
                    {
                        parsed = item;
                        break;
                    }
                }

                if (parsed is null)
                {
                    foreach (var item in collection)
                    {
                        item.Dispose();
                    }

                    return BadRequest(new { error = "Certificate must include a private key." });
                }

                var encryptedBytes = collection.Export(
                    System.Security.Cryptography.X509Certificates.X509ContentType.Pfx,
                    certificateService.GetPfxPassword())
                    ?? throw new InvalidOperationException("Failed to export encrypted PFX.");
                var encryptedBase64 = Convert.ToBase64String(encryptedBytes);

                var sans = CertificateService.ExtractSans(parsed);
                var domain = !string.IsNullOrWhiteSpace(request.Domain)
                    ? request.Domain.Trim()
                    : (sans.FirstOrDefault() ?? parsed.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.DnsName, false));

                var entity = new TlsCertificate
                {
                    Domain = domain,
                    Pem = encryptedBase64,
                    Format = "pfx",
                    IssuedAtUtc = parsed.NotBefore.ToUniversalTime(),
                    ExpiresAtUtc = parsed.NotAfter.ToUniversalTime(),
                    ChallengeType = "manual",
                    Environment = "manual",
                    AutoRenew = false,
                };

                foreach (var item in collection)
                {
                    item.Dispose();
                }

                await certificateRepository.AddAsync(entity, cancellationToken).ConfigureAwait(false);

                if (request.SetAsAdmin)
                {
                    await settingsRepository.Write(CertificateService.AdminCertificateIdSettingKey, entity.Id.ToString()).ConfigureAwait(false);
                }

                await certificateService.ReloadSnapshotAsync(ensureFallback: true, cancellationToken).ConfigureAwait(false);
                return Ok(await BuildOverviewAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                return BadRequest(new { error = $"Invalid certificate data: {ex.Message}" });
            }
        }

        [HttpDelete("{id:guid}")]
        public async Task<ActionResult<CertificatesOverviewDto>> DeleteCertificate(
            Guid id,
            CancellationToken cancellationToken)
        {
            var deleted = await certificateRepository.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            if (!deleted)
            {
                return NotFound(new { error = $"Certificate '{id}' was not found." });
            }

            await certificateService.ReloadSnapshotAsync(ensureFallback: true, cancellationToken).ConfigureAwait(false);
            return Ok(await BuildOverviewAsync(cancellationToken).ConfigureAwait(false));
        }

        private async Task<CertificatesOverviewDto> BuildOverviewAsync(CancellationToken cancellationToken)
        {
            var records = await certificateRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            var adminId = certificateService.AdminCertificateId;
            var acme = await acmeService.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            var (lastAttempt, lastError) = await acmeService.GetLastAttemptStatusAsync().ConfigureAwait(false);

            var items = records.Select(r => MapRecord(certificateService, r, adminId)).ToList();

            return new CertificatesOverviewDto(
                AdminCertificateId: adminId,
                Certificates: items,
                DetectedPublicIps: acmeService.GetDetectedPublicIps(),
                Acme: acme,
                LastAcmeAttemptUtc: lastAttempt,
                LastAcmeError: lastError);
        }

        private static TlsCertificateDto MapRecord(CertificateService certService, TlsCertificate record, Guid? adminId)
        {
            var algorithm = string.Empty;
            var thumbprint = string.Empty;
            IReadOnlyList<string> sans = [];

            try
            {
                using var parsed = certService.LoadCertificate(record);
                algorithm = parsed.SignatureAlgorithm.FriendlyName ?? parsed.SignatureAlgorithm.Value ?? string.Empty;
                thumbprint = parsed.Thumbprint;
                sans = CertificateService.ExtractSans(parsed);
            }
            catch
            {
                // Leave metadata empty if record fails to parse
            }

            return new TlsCertificateDto(
                Id: record.Id,
                Domain: record.Domain,
                Format: record.Format,
                IssuedAtUtc: record.IssuedAtUtc,
                ExpiresAtUtc: record.ExpiresAtUtc,
                ChallengeType: record.ChallengeType,
                Environment: record.Environment,
                AutoRenew: record.AutoRenew,
                IsAdminCertificate: adminId.HasValue && record.Id == adminId.Value,
                Algorithm: algorithm,
                Thumbprint: thumbprint,
                SubjectAlternativeNames: sans);
        }
    }
}
