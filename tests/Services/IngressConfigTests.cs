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
                Assert.Equal("kestrel", defaults.DefaultPolicy);
                Assert.Equal("kestrel", defaults.EmptySniAction);
                Assert.Equal("[::]:80", defaults.HttpListen);
                Assert.Equal("[::]:443", defaults.TlsListen);
                Assert.Equal("[::]:443", defaults.QuicListen);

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
                    HandshakeTimeoutMs: 2500,
                    AltTlsListen: "0.0.0.0:23443",
                    AltQuicListen: "0.0.0.0:23443",
                    DefaultDynamicRequireAuth: true,
                    Ipv4Subnet: "198.51.100.0/24",
                    Ipv4HmacAuth: false,
                    Ipv6HmacPrefix: "2a12:bec4:1bb0:dfc::/64",
                    Ipv6IidTopFixedBits: 8,
                    Ipv6IidTopFixedValue: "67",
                    Ipv6IidBottomFixedBits: 8,
                    Ipv6IidBottomFixedValue: "67",
                    Ipv6HmacSecret: "test-secret",
                    Ipv6WindowSecs: 3600,
                    Ipv4CgnatPrefixLen: 24,
                    SlidingExtendSecs: 300,
                    MaxAllowedEntries: 65536,
                    AltPortGrantsAuth: false));

                await repo.CreateRouteAsync(new UpsertSniRouteRequest(
                    Name: "NPM",
                    Enabled: true,
                    Priority: 10,
                    Pattern: ".tranny.eu.cc",
                    Protocols: ["tls", "quic"],
                    Target: "[2a12:bec4:1bb0:dfc::2]:443",
                    Mode: "direct",
                    ProxyProtocol: "none",
                    OutboundBind: null,
                    RequireAuth: false));

                var listEntity = new Mendako.Models.DomainList
                {
                    Name = "ProxyList",
                    Enabled = true,
                    MatchSubdomains = true,
                    DomainsJson = JsonSerializer.Serialize(new[] { "youtube.com" }),
                    ExcludeDomainsJson = JsonSerializer.Serialize(new[] { "studio.youtube.com" }),
                };
                await db.DomainLists.AddAsync(listEntity);
                await db.SaveChangesAsync();

                await repo.CreateRouteAsync(new UpsertSniRouteRequest(
                    Name: "Video List Route",
                    Enabled: true,
                    Priority: 15,
                    Pattern: "",
                    Protocols: ["tls", "quic"],
                    Target: "127.0.0.1:9050",
                    Mode: "socks5",
                    ProxyProtocol: "none",
                    OutboundBind: null,
                    DomainListId: listEntity.Id));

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
                Assert.False(root.GetProperty("sni_routes")[0].GetProperty("require_auth").GetBoolean());
                Assert.Equal(listEntity.Id.ToString(), root.GetProperty("sni_routes")[1].GetProperty("domain_list_id").GetString());
                var exportedList = root.GetProperty("domain_lists").GetProperty(listEntity.Id.ToString());
                Assert.Contains("youtube.com", exportedList.GetProperty("suffixes").EnumerateArray().Select(e => e.GetString()));
                Assert.Contains("studio.youtube.com", exportedList.GetProperty("exc_suffixes").EnumerateArray().Select(e => e.GetString()));
                Assert.Equal("0.0.0.0:23443", root.GetProperty("listeners").GetProperty("alt_tls_listen").GetString());
                Assert.Equal("v2", root.GetProperty("listeners").GetProperty("kestrel_proxy_protocol").GetString());
                Assert.Equal("198.51.100.0/24", root.GetProperty("auth").GetProperty("ipv4_subnet").GetString());
                Assert.Equal("67", root.GetProperty("auth").GetProperty("ipv6_iid_top_fixed_value").GetString());
                Assert.Equal(24, root.GetProperty("auth").GetProperty("ipv4_cgnat_prefix_len").GetInt32());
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

        [Fact]
        public async Task DnsHttpsRecordNode_GeneratesHttpsServiceBindingAndAddressRecords()
        {
            var node = new Mendako.Scripts.Default.Dns.DnsHttpsRecordNode
            {
                UseIngressProxyTargets = false,
                AltPortOverride = 23443,
                AlpnProtocols = ["h2", "h3"],
                ManualIpv4Hints = ["203.0.113.10"],
                ManualIpv6Hints = ["2a12:bec4:1bb0:dfc:6700::67"],
                TtlSeconds = 120,
            };

            var q = new ARSoft.Tools.Net.Dns.DnsMessage();
            q.Questions.Add(new ARSoft.Tools.Net.Dns.DnsQuestion(
                ARSoft.Tools.Net.DomainName.Parse("ChatGPT.com"),
                ARSoft.Tools.Net.Dns.RecordType.Https,
                ARSoft.Tools.Net.Dns.RecordClass.INet));

            var ctx = new Mendako.Dns.DnsContext
            {
                Request = q,
            };

            await node.Process(ctx);
            Mendako.Dns.DnsRecordHelper.RestoreQuestionCasing(ctx.Request, ctx.Response);
            Assert.NotNull(ctx.Response);
            var https = Assert.IsType<ARSoft.Tools.Net.Dns.HttpsRecord>(Assert.Single(ctx.Response.AnswerRecords));
            Assert.Equal("ChatGPT.com", https.Name.ToString().TrimEnd('.'));
            Assert.Equal((ushort)1, https.Priority);
            Assert.Equal((ushort)23443, ((ARSoft.Tools.Net.Dns.PortServiceBindingParameter)https.Parameters[ARSoft.Tools.Net.Dns.ServiceBindingParameterKey.Port]).Port);
            var v4Param = Assert.IsType<ARSoft.Tools.Net.Dns.UnknownServiceBindingParameter>(https.Parameters[ARSoft.Tools.Net.Dns.ServiceBindingParameterKey.IPv4Hint]);
            Assert.Equal(System.Net.IPAddress.Parse("203.0.113.10").GetAddressBytes(), v4Param.ValueData);
            var v6Param = Assert.IsType<ARSoft.Tools.Net.Dns.UnknownServiceBindingParameter>(https.Parameters[ARSoft.Tools.Net.Dns.ServiceBindingParameterKey.IPv6Hint]);
            Assert.Equal(System.Net.IPAddress.Parse("2a12:bec4:1bb0:dfc:6700::67").GetAddressBytes(), v6Param.ValueData);

            var qA = new ARSoft.Tools.Net.Dns.DnsMessage();
            qA.Questions.Add(new ARSoft.Tools.Net.Dns.DnsQuestion(
                ARSoft.Tools.Net.DomainName.Parse("ChatGPT.com"),
                ARSoft.Tools.Net.Dns.RecordType.A,
                ARSoft.Tools.Net.Dns.RecordClass.INet));
            var ctxA = new Mendako.Dns.DnsContext { Request = qA };
            await node.Process(ctxA);
            var aRec = Assert.IsType<ARSoft.Tools.Net.Dns.ARecord>(Assert.Single(ctxA.Response.AnswerRecords));
            Assert.Equal("203.0.113.10", aRec.Address.ToString());

            var qAaaa = new ARSoft.Tools.Net.Dns.DnsMessage();
            qAaaa.Questions.Add(new ARSoft.Tools.Net.Dns.DnsQuestion(
                ARSoft.Tools.Net.DomainName.Parse("ChatGPT.com"),
                ARSoft.Tools.Net.Dns.RecordType.Aaaa,
                ARSoft.Tools.Net.Dns.RecordClass.INet));
            var ctxAaaa = new Mendako.Dns.DnsContext { Request = qAaaa };
            await node.Process(ctxAaaa);
            var aaaaRec = Assert.IsType<ARSoft.Tools.Net.Dns.AaaaRecord>(Assert.Single(ctxAaaa.Response.AnswerRecords));
            Assert.Equal("2a12:bec4:1bb0:dfc:6700::67", aaaaRec.Address.ToString());
        }

        [Fact]
        public void ComputeNarrowedAnyIpPrefix_NarrowsSlash64ByTopFixedBits()
        {
            var settings = new IngressSettingsDto(
                Enabled: true,
                HttpListen: "[::]:80",
                TlsListen: "[::]:443",
                QuicListen: "[::]:443",
                EmptySniAction: "kestrel",
                EmptySniTarget: null,
                DefaultPolicy: "kestrel",
                DefaultTarget: null,
                ResolverMode: "cloudflare_dot",
                ResolverServers: [],
                ResolverIpv6: true,
                HandshakeTimeoutMs: 3000,
                AltTlsListen: null,
                AltQuicListen: null,
                DefaultDynamicRequireAuth: true,
                Ipv4Subnet: null,
                Ipv4HmacAuth: false,
                Ipv6HmacPrefix: "2a12:bec4:1de0:408::/64",
                Ipv6IidTopFixedBits: 8,
                Ipv6IidTopFixedValue: "67",
                Ipv6IidBottomFixedBits: 8,
                Ipv6IidBottomFixedValue: "67",
                Ipv6HmacSecret: "sec",
                Ipv6WindowSecs: 3600,
                Ipv4CgnatPrefixLen: 32,
                SlidingExtendSecs: 300,
                MaxAllowedEntries: 65536,
                AltPortGrantsAuth: false);

            var narrowed = Mendako.Services.Ingress.ProxyEdgeHostedService.ComputeNarrowedAnyIpPrefix(settings);
            Assert.Equal("2a12:bec4:1de0:408:6700::/72", narrowed);
        }
    }
}
