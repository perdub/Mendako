using Mendako.Controllers;
using Mendako.DTOs;
using Mendako.Repositories;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using AppContext = Mendako.AppContext;

namespace tests.Services
{
    public class AcmeAndSystemTests
    {
        [Fact]
        public void WellKnownController_ServesRegisteredChallenge_AndReturnsNotFoundForUnknown()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<NetworkInterfaceMonitorService>();
            services.AddSingleton<AcmeService>();
            using var provider = services.BuildServiceProvider();

            var acme = provider.GetRequiredService<AcmeService>();
            var controller = new WellKnownController(acme);

            acme.SetHttpChallenge("tok-123", "tok-123.thumbprint");
            var okResult = Assert.IsType<ContentResult>(controller.GetAcmeChallenge("tok-123"));
            Assert.Equal("text/plain", okResult.ContentType);
            Assert.Equal("tok-123.thumbprint", okResult.Content);

            acme.RemoveHttpChallenge("tok-123");
            Assert.IsType<NotFoundResult>(controller.GetAcmeChallenge("tok-123"));
        }

        [Fact]
        public async Task AcmeService_PersistsSettings_AndValidatesTargets()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-acme-tests-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={tempDbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddSingleton<NetworkInterfaceMonitorService>();
                services.AddSingleton<AcmeService>();
                services.AddSingleton<CertificateService>();

                using var provider = services.BuildServiceProvider();
                await using (var scope = provider.CreateAsyncScope())
                {
                    await scope.ServiceProvider.GetRequiredService<AppContext>().Database.EnsureCreatedAsync();
                }

                var acme = provider.GetRequiredService<AcmeService>();
                var certService = provider.GetRequiredService<CertificateService>();

                var saved = await acme.SaveSettingsAsync(new UpdateAcmeSettingsRequest(
                    Enabled: true,
                    Environment: "staging",
                    ChallengeType: "http-01",
                    Email: "test@example.com",
                    TargetMode: "manual",
                    ManualIdentifiers: []));

                Assert.Equal("staging", saved.Environment);
                Assert.Equal("manual", saved.TargetMode);
                Assert.Equal("test@example.com", saved.Email);

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    acme.IssueCertificateAsync(
                        certService,
                        new IssueCertificateRequest(
                            Domain: null,
                            Environment: "staging",
                            ChallengeType: "http-01",
                            Email: "test@example.com",
                            AutoRenew: true,
                            SetAsAdmin: true)));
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
        public async Task SystemController_ResetDatabase_DeletesSqliteDatabaseFile()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-reset-tests-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={tempDbPath}"));
                services.AddScoped<SettingsRepository>();

                using var provider = services.BuildServiceProvider();
                await using (var scope = provider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.EnsureCreatedAsync();
                    var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
                    await settings.Write("test_key", "test_value");
                    Assert.True(File.Exists(tempDbPath));

                    var lifetime = new FakeHostApplicationLifetime();
                    var logger = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SystemController>>();
                    var controller = new SystemController(db, lifetime, logger);

                    var result = await controller.ResetDatabaseAndRestart(restart: false);
                    Assert.IsType<OkObjectResult>(result);
                    Assert.False(File.Exists(tempDbPath));
                    Assert.False(lifetime.StopCalled);

                    var restartResult = controller.RestartHost(restart: false);
                    Assert.IsType<OkObjectResult>(restartResult);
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

        private sealed class FakeHostApplicationLifetime : IHostApplicationLifetime
        {
            public bool StopCalled { get; private set; }
            public CancellationToken ApplicationStarted => CancellationToken.None;
            public CancellationToken ApplicationStopping => CancellationToken.None;
            public CancellationToken ApplicationStopped => CancellationToken.None;
            public void StopApplication() => StopCalled = true;
        }
    }
}
