using System.Security.Cryptography;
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
        public async Task LoadOrCreateCertificateAsync_CreatesAndPersistsPfxInSettings_AndReloadsSameCert()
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
                        var settings = verifyScope.ServiceProvider.GetRequiredService<SettingsRepository>();
                        var savedPfx = await settings.Read(CertificateService.AdminCertificateSettingKey);
                        Assert.False(string.IsNullOrWhiteSpace(savedPfx));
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

        private static ServiceProvider CreateServiceProvider(string dbPath)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={dbPath}"));
            services.AddScoped<SettingsRepository>();
            services.AddSingleton<CertificateService>();
            return services.BuildServiceProvider();
        }
    }
}
