using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Mendako.Models;
using Mendako.Repositories;
using Mendako.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using AppContext = Mendako.AppContext;

namespace tests.Services
{
    public class CertificateServiceTests(ITestOutputHelper output)
    {
        [Fact]
        public async Task LoadOrCreateCertificateAsync_CreatesAndPersistsInCertificatesTable_AndReloadsSameCert()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-cert-tests-{Guid.NewGuid():N}.db");

            try
            {
                string firstThumbprint;

                using (var provider = CreateServiceProvider(tempDbPath))
                {
                    await using (var scope = provider.CreateAsyncScope())
                    {
                        var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                        await db.Database.EnsureCreatedAsync();
                    }

                    var certService = provider.GetRequiredService<CertificateService>();
                    await certService.LoadOrCreateCertificateAsync();

                    Assert.NotNull(certService.CurrentCertificate);
                    Assert.True(certService.CurrentCertificate.HasPrivateKey);
                    Assert.Same(certService.CurrentCertificate, certService.SelectCertificate(null, null));
                    output.WriteLine($"Generated cert algorithm: {certService.CurrentCertificate.SignatureAlgorithm.FriendlyName} ({certService.CurrentCertificate.SignatureAlgorithm.Value}), MLDsa.IsSupported={MLDsa.IsSupported}");

#pragma warning disable SYSLIB5006
                    if (MLDsa.IsSupported)
                    {
                        Assert.StartsWith("2.16.840.1.101.3.4.3.", certService.CurrentCertificate.SignatureAlgorithm.Value, StringComparison.Ordinal);
                    }
#pragma warning restore SYSLIB5006

                    firstThumbprint = certService.CurrentCertificate.Thumbprint;

                    await using (var verifyScope = provider.CreateAsyncScope())
                    {
                        var certRepo = verifyScope.ServiceProvider.GetRequiredService<CertificateRepository>();
                        var settings = verifyScope.ServiceProvider.GetRequiredService<SettingsRepository>();

                        var saved = await certRepo.GetAllAsync();
                        Assert.Single(saved);
                        Assert.Equal("self-signed", saved[0].ChallengeType);

                        var adminId = await settings.Read(CertificateService.AdminCertificateIdSettingKey);
                        Assert.Equal(saved[0].Id.ToString(), adminId);
                    }
                }

                using (var reloadProvider = CreateServiceProvider(tempDbPath))
                {
                    var reloadedCertService = reloadProvider.GetRequiredService<CertificateService>();
                    await reloadedCertService.LoadOrCreateCertificateAsync();

                    Assert.NotNull(reloadedCertService.CurrentCertificate);
                    Assert.Equal(firstThumbprint, reloadedCertService.CurrentCertificate.Thumbprint);
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDbPath))
                {
                    File.Delete(tempDbPath);
                }
            }
        }

        [Fact]
        public async Task SelectCertificate_SupportsWildcardSniAndAdminSelection()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-cert-sni-{Guid.NewGuid():N}.db");

            try
            {
                using var provider = CreateServiceProvider(tempDbPath);
                await using (var scope = provider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.EnsureCreatedAsync();

                    var certRepo = scope.ServiceProvider.GetRequiredService<CertificateRepository>();
                    var adminCert = CreateEcdsaPemRecord("admin.example.com");
                    var wildcardDohCert = CreateEcdsaPemRecord("*.dns.example.com");
                    var exactDohCert = CreateEcdsaPemRecord("doh.special.net");

                    await certRepo.AddAsync(adminCert);
                    await certRepo.AddAsync(wildcardDohCert);
                    await certRepo.AddAsync(exactDohCert);

                    var certService = provider.GetRequiredService<CertificateService>();
                    await certService.LoadOrCreateCertificateAsync();
                    await certService.SetAdminCertificateAsync(adminCert.Id);

                    var adminThumb = CertificateService.LoadX509(adminCert.Pem, "pem").Thumbprint;
                    var wildcardThumb = CertificateService.LoadX509(wildcardDohCert.Pem, "pem").Thumbprint;
                    var exactThumb = CertificateService.LoadX509(exactDohCert.Pem, "pem").Thumbprint;

                    Assert.Equal(adminThumb, certService.SelectCertificate(null, null)?.Thumbprint);
                    Assert.Equal(adminThumb, certService.SelectCertificate(null, "unknown.host")?.Thumbprint);
                    Assert.Equal(adminThumb, certService.SelectCertificate(null, "admin.example.com")?.Thumbprint);

                    Assert.Equal(exactThumb, certService.SelectCertificate(null, "doh.special.net")?.Thumbprint);
                    Assert.Equal(wildcardThumb, certService.SelectCertificate(null, "node1.dns.example.com")?.Thumbprint);
                    Assert.Equal(wildcardThumb, certService.SelectCertificate(null, "EU.DNS.EXAMPLE.COM")?.Thumbprint);

                    // Multi-level subdomain and apex do NOT match single-label wildcard *.dns.example.com
                    Assert.Equal(adminThumb, certService.SelectCertificate(null, "a.b.dns.example.com")?.Thumbprint);
                    Assert.Equal(adminThumb, certService.SelectCertificate(null, "dns.example.com")?.Thumbprint);
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDbPath))
                {
                    File.Delete(tempDbPath);
                }
            }
        }

        private static TlsCertificate CreateEcdsaPemRecord(string domain)
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest($"CN={domain}", ecdsa, HashAlgorithmName.SHA256);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(domain);
            req.CertificateExtensions.Add(san.Build());

            var now = DateTimeOffset.UtcNow;
            using var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddDays(90));
            var pem = cert.ExportCertificatePem().TrimEnd() + "\n" + ecdsa.ExportPkcs8PrivateKeyPem().TrimStart();

            return new TlsCertificate
            {
                Domain = domain,
                Pem = pem,
                Format = "pem",
                IssuedAtUtc = cert.NotBefore.ToUniversalTime(),
                ExpiresAtUtc = cert.NotAfter.ToUniversalTime(),
                ChallengeType = "manual",
                Environment = "manual",
                AutoRenew = false,
            };
        }

        private static ServiceProvider CreateServiceProvider(string dbPath)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={dbPath}"));
            services.AddScoped<SettingsRepository>();
            services.AddScoped<CertificateRepository>();
            services.AddSingleton<CertificateService>();
            return services.BuildServiceProvider();
        }
    }
}
