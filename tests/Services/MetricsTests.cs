using System.Net;
using Mendako.Controllers;
using Mendako.DTOs;
using Mendako.Repositories;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Mendako.Services.Ingress;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using AppContext = Mendako.AppContext;

namespace tests.Services
{
    public class MetricsTests
    {
        [Fact]
        public async Task MetricsController_ReturnsOverviewAndRuntimeGcMetrics_AndRespectsRuntimeToggle()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-metrics-{Guid.NewGuid():N}.db");
            try
            {
                var config = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Metrics:Enabled"] = "false",
                    })
                    .Build();

                var services = new ServiceCollection();
                services.AddLogging();
                services.AddSingleton<IConfiguration>(config);
                services.AddSingleton<RuntimeMetricsState>();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddSingleton<ScriptCompiler>();
                services.AddSingleton<ScriptManager<DnsScript>>();
                services.AddSingleton<GraphManager<DnsScript>>();
                services.AddSingleton<DnsListenService>();
                services.AddSingleton<IHostEnvironment>(new StubHostEnvironment());
                services.AddSingleton<ProxyEdgeHostedService>();
                services.AddSingleton<SystemMetricsService>();

                using var sp = services.BuildServiceProvider();
                await using (var scope = sp.CreateAsyncScope())
                {
                    await scope.ServiceProvider.GetRequiredService<AppContext>().Database.EnsureCreatedAsync();
                }

                var state = sp.GetRequiredService<RuntimeMetricsState>();
                await state.InitializeAsync(sp);
                Assert.False(state.IsEnabled);

                var metricsService = sp.GetRequiredService<SystemMetricsService>();
                var controller = new MetricsController(metricsService);

                // While disabled, GetOverview does not sample history
                var disabledOverview = Assert.IsType<OkObjectResult>(controller.Get().Result);
                var disabledDto = Assert.IsType<MetricsOverviewDto>(disabledOverview.Value);
                Assert.Empty(disabledDto.History);

                // Toggle ON at runtime via SettingsController
                await using (var scope = sp.CreateAsyncScope())
                {
                    var settingsRepo = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
                    var settingsController = new SettingsController(settingsRepo, runtimeMetricsState: state);
                    await settingsController.Set(RuntimeMetricsState.SettingKey, new SetSettingRequest("true"), CancellationToken.None);
                }

                Assert.True(state.IsEnabled);
                var overviewResult = Assert.IsType<OkObjectResult>(controller.Get().Result);
                var overview = Assert.IsType<MetricsOverviewDto>(overviewResult.Value);
                Assert.True(overview.ProcessorCount >= 1);
                Assert.NotEmpty(overview.History);

                var runtimeResult = Assert.IsType<OkObjectResult>(controller.GetRuntime().Result);
                var runtime = Assert.IsType<RuntimeGcMetricsDto>(runtimeResult.Value);
                Assert.True(runtime.TotalAllocatedBytes > 0);
                Assert.True(runtime.WorkingSetMb > 0);
                Assert.True(runtime.ProcessThreads >= 1);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
        }

        [Fact]
        public async Task DnsClientStore_RuntimeStatsRespectRuntimeMetricsToggle()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-client-metrics-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
                services.AddSingleton<RuntimeMetricsState>();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddSingleton<DnsClientStore>();
                services.AddScoped<DnsClientRepository>();

                using var sp = services.BuildServiceProvider();
                Guid clientId;
                await using (var scope = sp.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.MigrateAsync();
                    var repo = scope.ServiceProvider.GetRequiredService<DnsClientRepository>();
                    var created = await repo.CreateAsync(new UpsertDnsClientRequest(
                        Name: "Probe",
                        Description: null,
                        Enabled: true,
                        AllowSniProxyAccess: false,
                        Tokens: ["probe123"],
                        Domains: [],
                        AllowedCidrs: [],
                        Tags: []));
                    clientId = created.Id;
                }

                var state = sp.GetRequiredService<RuntimeMetricsState>();
                var store = sp.GetRequiredService<DnsClientStore>();

                // Disabled at runtime: ResolveClientAsync works, stats are not recorded
                state.SetEnabled(false);
                var idOff = await store.ResolveClientAsync("probe123", null, IPAddress.Parse("192.0.2.1"));
                Assert.NotNull(idOff);
                Assert.False(store.TryGetRuntimeStats(clientId, out _, out _, out _, out var countOff));
                Assert.Equal(0, countOff);

                // Re-enabled at runtime: stats resume recording
                state.SetEnabled(true);
                var idOn = await store.ResolveClientAsync("probe123", null, IPAddress.Parse("192.0.2.1"));
                Assert.NotNull(idOn);
                Assert.True(store.TryGetRuntimeStats(clientId, out var lastSeenUtc, out var lastSeenIp, out var matchedBy, out var countOn));
                Assert.NotNull(lastSeenUtc);
                Assert.Equal("192.0.2.1", lastSeenIp);
                Assert.Equal("token", matchedBy);
                Assert.Equal(1, countOn);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
        }

        private sealed class StubHostEnvironment : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = Environments.Development;
            public string ApplicationName { get; set; } = "Mendako.Tests";
            public string ContentRootPath { get; set; } = Path.GetTempPath();
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }
    }
}
