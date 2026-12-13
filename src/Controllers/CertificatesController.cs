using System.Security.Cryptography.X509Certificates;
using Mendako.DTOs;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/certificates")]
    public class CertificatesController(
        CertificateService certificateService,
        AcmeService acmeService) : ControllerBase
    {
        [HttpGet("status")]
        public async Task<ActionResult<CertificateStatusDto>> GetStatus(CancellationToken cancellationToken)
        {
            return Ok(await BuildStatusAsync(cancellationToken).ConfigureAwait(false));
        }

        [HttpPost("acme/config")]
        public async Task<ActionResult<CertificateStatusDto>> SaveAcmeConfig(
            [FromBody] UpdateAcmeSettingsRequest request,
            CancellationToken cancellationToken)
        {
            await acmeService.SaveSettingsAsync(request, cancellationToken).ConfigureAwait(false);
            return Ok(await BuildStatusAsync(cancellationToken).ConfigureAwait(false));
        }

        [HttpPost("acme/issue")]
        public async Task<ActionResult<CertificateStatusDto>> IssueAcme(
            [FromBody] UpdateAcmeSettingsRequest? request,
            CancellationToken cancellationToken)
        {
            if (request is not null)
            {
                await acmeService.SaveSettingsAsync(request, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await acmeService.IssueCertificateAsync(certificateService, cancellationToken).ConfigureAwait(false);
                return Ok(await BuildStatusAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                return BadRequest(new { error = ex.Message });
            }
        }

        [HttpPost("self-signed")]
        public async Task<ActionResult<CertificateStatusDto>> UseSelfSigned(CancellationToken cancellationToken)
        {
            await certificateService.ResetToSelfSignedAsync().ConfigureAwait(false);
            return Ok(await BuildStatusAsync(cancellationToken).ConfigureAwait(false));
        }

        private async Task<CertificateStatusDto> BuildStatusAsync(CancellationToken cancellationToken)
        {
            var cert = certificateService.CurrentCertificate;
            var acme = await acmeService.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            var (lastAttempt, lastError) = await acmeService.GetLastAttemptStatusAsync().ConfigureAwait(false);
            var sans = ExtractSans(cert);

            return new CertificateStatusDto(
                Source: certificateService.IsAcmeCertificate ? "acme" : "self-signed",
                Subject: cert?.Subject ?? string.Empty,
                SubjectAlternativeNames: sans,
                Algorithm: cert?.SignatureAlgorithm.FriendlyName ?? cert?.SignatureAlgorithm.Value ?? string.Empty,
                Thumbprint: cert?.Thumbprint ?? string.Empty,
                NotBeforeUtc: cert?.NotBefore.ToUniversalTime() ?? DateTime.MinValue,
                NotAfterUtc: cert?.NotAfter.ToUniversalTime() ?? DateTime.MinValue,
                DetectedPublicIps: acmeService.GetDetectedPublicIps(),
                Acme: acme,
                LastAcmeAttemptUtc: lastAttempt,
                LastAcmeError: lastError);
        }

        private static IReadOnlyList<string> ExtractSans(X509Certificate2? cert)
        {
            if (cert is null)
            {
                return [];
            }

            var results = new List<string>();
            foreach (var ext in cert.Extensions)
            {
                if (ext is X509SubjectAlternativeNameExtension san)
                {
                    results.AddRange(san.EnumerateDnsNames());
                    results.AddRange(san.EnumerateIPAddresses().Select(ip => ip.ToString()));
                }
            }

            return results;
        }
    }
}
