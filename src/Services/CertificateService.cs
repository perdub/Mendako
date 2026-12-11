using Mendako.Repositories;
using Microsoft.AspNetCore.Connections;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Mendako.Services
{
    public sealed class CertificateService(
        IServiceProvider serviceProvider,
        ILogger<CertificateService> logger) : BackgroundService
    {
        public const string AdminCertificateSettingKey = "admin_tls_pfx";

        private X509Certificate2? _currentCertificate;

        public X509Certificate2? CurrentCertificate => Volatile.Read(ref _currentCertificate);

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await LoadOrCreateCertificateAsync().ConfigureAwait(false);
            await base.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        public X509Certificate2? SelectCertificate(ConnectionContext? connection, string? hostName)
        {
            return Volatile.Read(ref _currentCertificate);
        }

        public void SetCertificate(X509Certificate2 certificate)
        {
            ArgumentNullException.ThrowIfNull(certificate);
            Interlocked.Exchange(ref _currentCertificate, certificate);
        }

        public async Task LoadOrCreateCertificateAsync()
        {
            if (Volatile.Read(ref _currentCertificate) is not null)
            {
                return;
            }

            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();

            var pfxBase64 = await settings.Read(AdminCertificateSettingKey).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(pfxBase64))
            {
                var pfxBytes = Convert.FromBase64String(pfxBase64);
                var loaded = X509CertificateLoader.LoadPkcs12(pfxBytes, ReadOnlySpan<char>.Empty);
                Interlocked.Exchange(ref _currentCertificate, loaded);
                logger.LogInformation(
                    "Loaded admin TLS certificate ({Algorithm}) from settings '{SettingKey}'.",
                    loaded.SignatureAlgorithm.FriendlyName ?? loaded.SignatureAlgorithm.Value,
                    AdminCertificateSettingKey);
                return;
            }

            var createdPfxBytes = CreateSelfSignedPfxBytes();
            await settings.Write(AdminCertificateSettingKey, Convert.ToBase64String(createdPfxBytes)).ConfigureAwait(false);

            var certificate = X509CertificateLoader.LoadPkcs12(createdPfxBytes, ReadOnlySpan<char>.Empty);
            Interlocked.Exchange(ref _currentCertificate, certificate);
            logger.LogInformation(
                "Generated and saved self-signed admin TLS certificate ({Algorithm}) to settings '{SettingKey}'.",
                certificate.SignatureAlgorithm.FriendlyName ?? certificate.SignatureAlgorithm.Value,
                AdminCertificateSettingKey);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "CertificateService background loop stopped.");
            }
        }

        private byte[] CreateSelfSignedPfxBytes()
        {
            var now = DateTimeOffset.UtcNow;

#pragma warning disable SYSLIB5006 // Type is for evaluation purposes only and is subject to change or removal in future updates.
            if (MLDsa.IsSupported)
            {
                using var mldsa = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa87);
                var request = new CertificateRequest(new X500DistinguishedName("CN=localhost"), mldsa);
                AddServerExtensions(request);

                using var ephemeral = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
                return ephemeral.Export(X509ContentType.Pfx);
            }
#pragma warning restore SYSLIB5006

            logger.LogWarning("ML-DSA is not supported by the current OS/OpenSSL environment; falling back to ECDSA P-256.");

            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var fallbackRequest = new CertificateRequest("CN=localhost", ecdsa, HashAlgorithmName.SHA256);
            AddServerExtensions(fallbackRequest);

            using var fallbackEphemeral = fallbackRequest.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
            return fallbackEphemeral.Export(X509ContentType.Pfx);
        }

        private static void AddServerExtensions(CertificateRequest request)
        {
            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(false, false, 0, false));
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    [new Oid("1.3.6.1.5.5.7.3.1")],
                    critical: false));

            var sanBuilder = new SubjectAlternativeNameBuilder();
            sanBuilder.AddDnsName("localhost");
            sanBuilder.AddDnsName("*.localhost");
            sanBuilder.AddIpAddress(IPAddress.Loopback);
            sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);
            request.CertificateExtensions.Add(sanBuilder.Build());
        }
    }
}
