using Mendako.Repositories;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AppContext = Mendako.AppContext;

namespace tests.Services
{
    public class AuthAndDnsSettingsTests
    {
        [Fact]
        public async Task AuthService_Argon2SetupLoginChangePassword_AndFastCookieVerification()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-auth-tests-{Guid.NewGuid():N}.db");

            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={tempDbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddSingleton<AuthService>();

                using var provider = services.BuildServiceProvider();
                await using (var scope = provider.CreateAsyncScope())
                {
                    await scope.ServiceProvider.GetRequiredService<AppContext>().Database.EnsureCreatedAsync();
                }

                var auth = provider.GetRequiredService<AuthService>();
                await auth.InitializeAsync();
                Assert.False(auth.IsConfigured);

                var setupToken = await auth.SetupPasswordAsync("secret-pass-1");
                Assert.True(auth.IsConfigured);
                Assert.True(auth.ValidateSessionToken(setupToken));
                Assert.False(auth.ValidateSessionToken("invalid.token.sig"));

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    auth.SetupPasswordAsync("another-pass"));

                Assert.Null(await auth.LoginAsync("wrong-password"));
                var loginToken = await auth.LoginAsync("secret-pass-1");
                Assert.NotNull(loginToken);
                Assert.True(auth.ValidateSessionToken(loginToken));

                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    auth.ChangePasswordAsync("wrong-password", "new-secret-2"));

                var rotatedToken = await auth.ChangePasswordAsync("secret-pass-1", "new-secret-2");
                Assert.True(auth.ValidateSessionToken(rotatedToken));
                Assert.False(auth.ValidateSessionToken(loginToken));
                Assert.Null(await auth.LoginAsync("secret-pass-1"));
                Assert.NotNull(await auth.LoginAsync("new-secret-2"));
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
        public async Task DnsListenService_ReloadConfigurationAsync_ReadsPlainDohAndLoggingSettings()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-dns-cfg-{Guid.NewGuid():N}.db");

            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={tempDbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddSingleton<ScriptCompiler>();
                services.AddSingleton<ScriptManager<DnsScript>>();
                services.AddSingleton<GraphManager<DnsScript>>();
                services.AddSingleton<DnsListenService>();

                using var provider = services.BuildServiceProvider();
                await using (var scope = provider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.EnsureCreatedAsync();
                    var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
                    await settings.Write("dns_plain_enabled", "false");
                    await settings.Write("doh_enabled", "false");
                    await settings.Write("dns_query_logging", "false");
                }

                var dnsService = provider.GetRequiredService<DnsListenService>();
                await dnsService.ReloadConfigurationAsync();

                Assert.False(dnsService.IsDohEnabled);
                Assert.False(dnsService.IsQueryLoggingEnabled);

                await using (var scope = provider.CreateAsyncScope())
                {
                    var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
                    await settings.Write("doh_enabled", "true");
                    await settings.Write("dns_query_logging", "true");
                }

                await dnsService.ReloadConfigurationAsync();
                Assert.True(dnsService.IsDohEnabled);
                Assert.True(dnsService.IsQueryLoggingEnabled);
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
    }
}
