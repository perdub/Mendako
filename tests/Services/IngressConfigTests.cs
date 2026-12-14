using System.Text.Json;
using Mendako.DTOs;
using Mendako.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AppContext = Mendako.AppContext;

namespace tests.Services
{
    public class IngressConfigTests
    {
        [Fact]
        public async Task IngressRepository_PersistsRoutesTunnelsAndSerializesNativeJson()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-ingress-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddScoped<IngressRepository>();

                using var sp = services.BuildServiceProvider();
                await using var scope = sp.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                await db.Database.MigrateAsync();

                var repo = scope.ServiceProvider.GetRequiredService<IngressRepository>();

                var defaults = await repo.GetSettingsAsync();
                Assert.Equal("drop", defaults.DefaultPolicy);

                await repo.UpdateSettingsAsync(new UpdateIngressSettingsRequest(
                    Enabled: true,
                    HttpListen: "0.0.0.0:80",
                    TlsListen: "0.0.0.0:443",
                    QuicListen: "0.0.0.0:443",
                    EmptySniAction: "drop",
                    EmptySniTarget: null,
                    DefaultPolicy: "dynamic_sni",
                    DefaultTarget: null,
                    ResolverMode: "cloudflare_dot",
                    ResolverServers: null,
                    ResolverIpv6: true,
                    HandshakeTimeoutMs: 2500));

                await repo.CreateRouteAsync(new UpsertSniRouteRequest(
                    Name: "NPM",
                    Enabled: true,
                    Priority: 10,
                    Pattern: ".tranny.eu.cc",
                    Protocols: ["tls", "quic"],
                    Target: "[2a12:bec4:1bb0:dfc::2]:443",
                    Mode: "direct",
                    ProxyProtocol: "none",
                    OutboundBind: null));

                await repo.CreateTunnelAsync(new UpsertNetworkTunnelRequest(
                    Name: "Brawl Stars",
                    Enabled: true,
                    Protocol: "both",
                    ListenAddress: "0.0.0.0",
                    ListenPort: 9339,
                    Target: "game.brawlstarsgame.com:9339",
                    OutboundBind: "64.188.70.237",
                    ProxyProtocol: "none"));

                var json = await repo.BuildNativeConfigJsonAsync(
                    "127.0.0.1:5080",
                    "127.0.0.1:5443",
                    "/tmp/mendako-kestrel.sock",
                    isDebug: false);

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                Assert.Equal("cloudflare_dot", root.GetProperty("dns_resolver").GetProperty("mode").GetString());
                var expectedKestrelHttp = OperatingSystem.IsWindows()
                    ? "127.0.0.1:5080"
                    : "unix:/tmp/mendako-kestrel.sock";
                Assert.Equal(expectedKestrelHttp, root.GetProperty("listeners").GetProperty("kestrel_http").GetString());
                Assert.Equal("127.0.0.1:5443", root.GetProperty("listeners").GetProperty("kestrel_https").GetString());
                Assert.Equal(".tranny.eu.cc", root.GetProperty("sni_routes")[0].GetProperty("pattern").GetString());
                Assert.Equal("0.0.0.0:9339", root.GetProperty("raw_forwards")[0].GetProperty("listen").GetString());
                Assert.Equal("64.188.70.237", root.GetProperty("raw_forwards")[0].GetProperty("outbound_bind").GetString());
                Assert.True(root.TryGetProperty("blocked_origin_ips", out var blockedProp));
                Assert.Equal(JsonValueKind.Array, blockedProp.ValueKind);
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
    }
}
