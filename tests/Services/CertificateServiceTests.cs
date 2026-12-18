using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Mendako.Models;
using Mendako.Repositories;
using Mendako.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using AppContext = Mendako.AppContext;

namespace tests.Services
{
    public class CertificateServiceTests(ITestOutputHelper output)
    {
        [Fact]
        public async Task LoadOrCreateCertificateAsync_CreatesEncryptedPfxWithSeparateSecret_AndReloadsSameCert()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-cert-tests-{Guid.NewGuid():N}.db");
            var tempSecretPath = Path.Combine(Path.GetTempPath(), $"mendako-cert-secret-{Guid.NewGuid():N}");

            try
            {
                string firstThumbprint;

                using (var provider = CreateServiceProvider(tempDbPath, tempSecretPath))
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
                    Assert.True(File.Exists(tempSecretPath));

                    await using (var verifyScope = provider.CreateAsyncScope())
                    {
                        var certRepo = verifyScope.ServiceProvider.GetRequiredService<CertificateRepository>();
                        var settings = verifyScope.ServiceProvider.GetRequiredService<SettingsRepository>();

                        var saved = await certRepo.GetAllAsync();
                        Assert.Single(saved);
                        Assert.Equal("pfx", saved[0].Format);
                        Assert.Equal("self-signed", saved[0].ChallengeType);

                        // Raw DB PFX cannot be opened without the separate secret
                        Assert.ThrowsAny<CryptographicException>(() =>
                            CertificateService.LoadX509(saved[0].Pem, "pfx", null));

                        var adminId = await settings.Read(CertificateService.AdminCertificateIdSettingKey);
                        Assert.Equal(saved[0].Id.ToString(), adminId);
                    }
                }

                using (var reloadProvider = CreateServiceProvider(tempDbPath, tempSecretPath))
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
                if (File.Exists(tempDbPath)) File.Delete(tempDbPath);
                if (File.Exists(tempSecretPath)) File.Delete(tempSecretPath);
            }
        }

        [Fact]
        public async Task LoadOrCreateCertificateAsync_MigratesLegacyPemAndUnencryptedPfxToEncryptedPfx()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-cert-mig-{Guid.NewGuid():N}.db");
            var tempSecretPath = Path.Combine(Path.GetTempPath(), $"mendako-cert-secret-{Guid.NewGuid():N}");

            try
            {
                using var provider = CreateServiceProvider(tempDbPath, tempSecretPath);
                await using var scope = provider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                await db.Database.EnsureCreatedAsync();

                var certRepo = scope.ServiceProvider.GetRequiredService<CertificateRepository>();
                var pemCert = CreateEcdsaPemRecord("legacy-pem.example.com");
                var unencryptedPfxCert = CreateUnencryptedPfxRecord("legacy-pfx.example.com");

                await certRepo.AddAsync(pemCert);
                await certRepo.AddAsync(unencryptedPfxCert);

                var certService = provider.GetRequiredService<CertificateService>();
                await certService.LoadOrCreateCertificateAsync();

                var secret = provider.GetRequiredService<CertificateSecretProvider>().GetOrCreatePassword();
                var updated = await certRepo.GetAllAsync();

                Assert.Equal(2, updated.Count);
                Assert.All(updated, row =>
                {
                    Assert.Equal("pfx", row.Format);
                    Assert.ThrowsAny<CryptographicException>(() => CertificateService.LoadX509(row.Pem, "pfx", null));
                    using var loaded = CertificateService.LoadX509(row.Pem, "pfx", secret);
                    Assert.True(loaded.HasPrivateKey);
                });
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDbPath)) File.Delete(tempDbPath);
                if (File.Exists(tempSecretPath)) File.Delete(tempSecretPath);
            }
        }

        [Fact]
        public async Task SelectCertificate_SupportsWildcardSniAndAdminSelection()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-cert-sni-{Guid.NewGuid():N}.db");
            var tempSecretPath = Path.Combine(Path.GetTempPath(), $"mendako-cert-secret-{Guid.NewGuid():N}");

            try
            {
                using var provider = CreateServiceProvider(tempDbPath, tempSecretPath);
                await using (var scope = provider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.EnsureCreatedAsync();

                    var certRepo = scope.ServiceProvider.GetRequiredService<CertificateRepository>();
                    var adminCert = CreateEcdsaPemRecord("admin.example.com");
                    var wildcardDohCert = CreateEcdsaPemRecord("*.dns.example.com");
                    var exactDohCert = CreateEcdsaPemRecord("doh.special.net");
                    var ipCert = CreateEcdsaPemRecord("2.26.76.191");

                    await certRepo.AddAsync(adminCert);
                    await certRepo.AddAsync(wildcardDohCert);
                    await certRepo.AddAsync(exactDohCert);
                    await certRepo.AddAsync(ipCert);

                    var certService = provider.GetRequiredService<CertificateService>();
                    await certService.LoadOrCreateCertificateAsync();
                    await certService.SetAdminCertificateAsync(adminCert.Id);

                    var adminThumb = certService.LoadCertificate((await certRepo.GetByIdAsync(adminCert.Id))!).Thumbprint;
                    var wildcardThumb = certService.LoadCertificate((await certRepo.GetByIdAsync(wildcardDohCert.Id))!).Thumbprint;
                    var exactThumb = certService.LoadCertificate((await certRepo.GetByIdAsync(exactDohCert.Id))!).Thumbprint;
                    var ipThumb = certService.LoadCertificate((await certRepo.GetByIdAsync(ipCert.Id))!).Thumbprint;

                    Assert.Equal(adminThumb, certService.SelectCertificate(null, null)?.Thumbprint);
                    Assert.Equal(adminThumb, certService.SelectCertificate(null, "unknown.host")?.Thumbprint);
                    Assert.Equal(adminThumb, certService.SelectCertificate(null, "admin.example.com")?.Thumbprint);

                    Assert.Equal(exactThumb, certService.SelectCertificate(null, "doh.special.net")?.Thumbprint);
                    Assert.Equal(wildcardThumb, certService.SelectCertificate(null, "node1.dns.example.com")?.Thumbprint);
                    Assert.Equal(wildcardThumb, certService.SelectCertificate(null, "EU.DNS.EXAMPLE.COM")?.Thumbprint);
                    Assert.Equal(ipThumb, certService.SelectCertificateContext(null, System.Net.IPAddress.Parse("2.26.76.191"))?.TargetCertificate.Thumbprint);
                    Assert.Equal(adminThumb, certService.SelectCertificateContext(null, System.Net.IPAddress.Parse("127.0.0.1"))?.TargetCertificate.Thumbprint);

                    Assert.Equal(adminThumb, certService.SelectCertificate(null, "a.b.dns.example.com")?.Thumbprint);
                    Assert.Equal(adminThumb, certService.SelectCertificate(null, "dns.example.com")?.Thumbprint);
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDbPath)) File.Delete(tempDbPath);
                if (File.Exists(tempSecretPath)) File.Delete(tempSecretPath);
            }
        }

        [Fact]
        public async Task LoadOrCreateCertificateAsync_PreservesIntermediateCertificatesInSslContext()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-cert-chain-{Guid.NewGuid():N}.db");
            var tempSecretPath = Path.Combine(Path.GetTempPath(), $"mendako-cert-secret-{Guid.NewGuid():N}");

            try
            {
                using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var rootReq = new CertificateRequest("CN=Test Root CA", rootKey, HashAlgorithmName.SHA256);
                rootReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 1, true));
                rootReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
                var now = DateTimeOffset.UtcNow;
                using var rootCert = rootReq.CreateSelfSigned(now.AddDays(-20), now.AddYears(5));

                using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var caReq = new CertificateRequest("CN=Test Intermediate CA", caKey, HashAlgorithmName.SHA256);
                caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
                using var caCert = caReq.Create(rootCert, now.AddDays(-10), now.AddYears(2), new byte[] { 9, 8, 7, 6 });
                using var caSigningCert = caCert.CopyWithPrivateKey(caKey);

                using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var leafReq = new CertificateRequest("CN=chain.example.com", leafKey, HashAlgorithmName.SHA256);
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName("chain.example.com");
                leafReq.CertificateExtensions.Add(san.Build());
                leafReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                using var leafWithoutKey = leafReq.Create(caSigningCert, now.AddDays(-1), now.AddDays(90), new byte[] { 1, 2, 3, 4 });
                using var leafWithKey = leafWithoutKey.CopyWithPrivateKey(leafKey);

                var sourceCollection = new X509Certificate2Collection
                {
                    leafWithKey,
                    caCert,
                };
                var unencryptedPfxBase64 = Convert.ToBase64String(sourceCollection.Export(X509ContentType.Pfx)!);

                using var provider = CreateServiceProvider(tempDbPath, tempSecretPath);
                await using var scope = provider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                await db.Database.EnsureCreatedAsync();

                var certRepo = scope.ServiceProvider.GetRequiredService<CertificateRepository>();
                await certRepo.AddAsync(new TlsCertificate
                {
                    Domain = "chain.example.com",
                    Pem = unencryptedPfxBase64,
                    Format = "pfx",
                    IssuedAtUtc = leafWithKey.NotBefore.ToUniversalTime(),
                    ExpiresAtUtc = leafWithKey.NotAfter.ToUniversalTime(),
                    ChallengeType = "http-01",
                    Environment = "production",
                    AutoRenew = true,
                });

                var certService = provider.GetRequiredService<CertificateService>();
                await certService.LoadOrCreateCertificateAsync();

                var sslContext = certService.SelectCertificateContext("chain.example.com");
                Assert.NotNull(sslContext);
                Assert.Equal(leafWithKey.Thumbprint, sslContext.TargetCertificate.Thumbprint);
                Assert.Contains(sslContext.IntermediateCertificates, c => c.Thumbprint == caCert.Thumbprint);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDbPath)) File.Delete(tempDbPath);
                if (File.Exists(tempSecretPath)) File.Delete(tempSecretPath);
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

        private static TlsCertificate CreateUnencryptedPfxRecord(string domain)
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest($"CN={domain}", ecdsa, HashAlgorithmName.SHA256);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(domain);
            req.CertificateExtensions.Add(san.Build());

            var now = DateTimeOffset.UtcNow;
            using var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddDays(90));
            var pfxBase64 = Convert.ToBase64String(cert.Export(X509ContentType.Pfx));

            return new TlsCertificate
            {
                Domain = domain,
                Pem = pfxBase64,
                Format = "pfx",
                IssuedAtUtc = cert.NotBefore.ToUniversalTime(),
                ExpiresAtUtc = cert.NotAfter.ToUniversalTime(),
                ChallengeType = "manual",
                Environment = "manual",
                AutoRenew = false,
            };
        }

        private static ServiceProvider CreateServiceProvider(string dbPath, string secretPath)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Certificates:SecretFilePath"] = secretPath,
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(config);
            services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={dbPath}"));
            services.AddScoped<SettingsRepository>();
            services.AddScoped<CertificateRepository>();
            services.AddSingleton<CertificateSecretProvider>();
            services.AddSingleton<CertificateService>();
            return services.BuildServiceProvider();
        }
    }
}
