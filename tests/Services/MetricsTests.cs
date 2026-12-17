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
        public void MetricsCompilationFlag_ControlsMetricsTypesAndQueryCounterExposure()
        {
            var assembly = typeof(DnsListenService).Assembly;

#if ENABLE_METRICS
            Assert.NotNull(assembly.GetType("Mendako.Services.SystemMetricsService"));
            Assert.NotNull(assembly.GetType("Mendako.Controllers.MetricsController"));
            Assert.NotNull(assembly.GetType("Mendako.DTOs.RuntimeGcMetricsDto"));
            Assert.NotNull(typeof(DnsListenService).GetMethod("GetQueryCounters"));
#else
            Assert.Null(assembly.GetType("Mendako.Services.SystemMetricsService"));
            Assert.Null(assembly.GetType("Mendako.Controllers.MetricsController"));
            Assert.Null(assembly.GetType("Mendako.DTOs.RuntimeGcMetricsDto"));
            Assert.Null(typeof(DnsListenService).GetMethod("GetQueryCounters"));
#endif
        }

#if ENABLE_METRICS
        [Fact]
        public async Task MetricsController_ReturnsOverviewAndRuntimeGcMetrics()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-metrics-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddSingleton<ScriptCompiler>();
                services.AddSingleton<ScriptManager<DnsScript>>();
                services.AddSingleton<GraphManager<DnsScript>>();
                services.AddSingleton<DnsListenService>();
                services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
                services.AddSingleton<IHostEnvironment>(new StubHostEnvironment());
                services.AddSingleton<ProxyEdgeHostedService>();
                services.AddSingleton<SystemMetricsService>();

                using var sp = services.BuildServiceProvider();
                await using (var scope = sp.CreateAsyncScope())
                {
                    await scope.ServiceProvider.GetRequiredService<AppContext>().Database.EnsureCreatedAsync();
                }

                var metricsService = sp.GetRequiredService<SystemMetricsService>();
                var controller = new MetricsController(metricsService);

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
#endif

        [Fact]
        public async Task DnsClientStore_RuntimeStatsRespectMetricsFlag()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-client-metrics-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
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

                var store = sp.GetRequiredService<DnsClientStore>();
                var identity = await store.ResolveClientAsync("probe123", null, IPAddress.Parse("192.0.2.1"));
                Assert.NotNull(identity);

                var hasStats = store.TryGetRuntimeStats(clientId, out var lastSeenUtc, out var lastSeenIp, out var matchedBy, out var queriesCount);
#if ENABLE_METRICS
                Assert.True(hasStats);
                Assert.NotNull(lastSeenUtc);
                Assert.Equal("192.0.2.1", lastSeenIp);
                Assert.Equal("token", matchedBy);
                Assert.Equal(1, queriesCount);
#else
                Assert.False(hasStats);
                Assert.Null(lastSeenUtc);
                Assert.Null(lastSeenIp);
                Assert.Null(matchedBy);
                Assert.Equal(0, queriesCount);
#endif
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

#if ENABLE_METRICS
        private sealed class StubHostEnvironment : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = Environments.Development;
            public string ApplicationName { get; set; } = "Mendako.Tests";
            public string ContentRootPath { get; set; } = Path.GetTempPath();
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }
#endif
    }
}
