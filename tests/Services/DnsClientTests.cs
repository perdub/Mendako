using System.Net;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.DTOs;
using Mendako.Repositories;
using Mendako.Scripts.Default.Dns;
using Mendako.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AppContext = Mendako.AppContext;

namespace tests.Services
{
    public class DnsClientTests
    {
        [Fact]
        public async Task DnsClientStore_ResolvesByTokenSubdomainCustomDomainAndCidrWithFusionCache()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-clients-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddSingleton<DnsClientStore>();
                services.AddScoped<DnsClientRepository>();

                using var sp = services.BuildServiceProvider();
                await using (var scope = sp.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.MigrateAsync();
                }

                var store = sp.GetRequiredService<DnsClientStore>();
                await using (var scope = sp.CreateAsyncScope())
                {
                    var repo = scope.ServiceProvider.GetRequiredService<DnsClientRepository>();
                    await repo.UpdateSettingsAsync(new UpdateDnsClientSettingsRequest(["dns.kursovaya.cv"]));

                    await repo.CreateAsync(new UpsertDnsClientRequest(
                        Name: "Mama",
                        Description: "Family phone",
                        Enabled: true,
                        AllowSniProxyAccess: true,
                        Tokens: ["mama", "r9k2m7p4x1"],
                        Domains: ["mama.external.org"],
                        AllowedCidrs: ["198.51.100.0/24"],
                        Tags: ["family", "vip"]));

                    await repo.CreateAsync(new UpsertDnsClientRequest(
                        Name: "Guest",
                        Description: "DNS only",
                        Enabled: true,
                        AllowSniProxyAccess: false,
                        Tokens: ["guest"],
                        Domains: [],
                        AllowedCidrs: [],
                        Tags: ["limited"]));
                }

                // 1. DoH token path match (/mama/dns-query or random token)
                var byToken = await store.ResolveClientAsync("r9k2m7p4x1", "dns.kursovaya.cv", IPAddress.Parse("1.2.3.4"));
                Assert.NotNull(byToken);
                Assert.Equal("Mama", byToken.Name);
                Assert.Equal("token", byToken.MatchedBy);

                // 2. DoT / DoQ subdomain match (mama.dns.kursovaya.cv)
                var bySubdomain = await store.ResolveClientAsync(null, "MAMA.dns.kursovaya.cv.", IPAddress.Parse("1.2.3.4"));
                Assert.NotNull(bySubdomain);
                Assert.Equal("Mama", bySubdomain.Name);
                Assert.Equal("subdomain", bySubdomain.MatchedBy);

                // 3. Delegated external custom domain match
                var byDomain = await store.ResolveClientAsync(null, "mama.external.org", IPAddress.Parse("1.2.3.4"));
                Assert.NotNull(byDomain);
                Assert.Equal("Mama", byDomain.Name);
                Assert.Equal("domain", byDomain.MatchedBy);

                // 4. Static IP / CIDR match
                var byCidr = await store.ResolveClientAsync(null, "dns.kursovaya.cv", IPAddress.Parse("198.51.100.42"));
                Assert.NotNull(byCidr);
                Assert.Equal("Mama", byCidr.Name);
                Assert.Equal("cidr", byCidr.MatchedBy);

                // 5. Unknown client returns null
                var unknown = await store.ResolveClientAsync(null, "dns.kursovaya.cv", IPAddress.Parse("203.0.113.99"));
                Assert.Null(unknown);

                // 6. Pipeline nodes: Identify + Check + RequireAuthorizedClient
                var matchedBranch = new DnsSetVerdict { VerdictMode = SetVerdictMode.Allow };
                var fallbackBranch = new DnsSetVerdict { VerdictMode = SetVerdictMode.Block };
                var checkNode = new DnsClientCheckNode
                {
                    Mode = ClientCheckMode.SniProxyAllowed,
                    OnMatch = matchedBranch,
                    Fallback = fallbackBranch,
                };
                var identifyNode = new DnsClientIdentifyNode(store)
                {
                    Next = checkNode,
                };

                var query = new DnsMessage();
                query.Questions.Add(new DnsQuestion(DomainName.Parse("chatgpt.com"), RecordType.Https, RecordClass.INet));
                var ctxMama = new DnsContext(new QueryReceivedEventArgs(query, TransportProtocol.Https, new IPEndPoint(IPAddress.Parse("1.2.3.4"), 55000)))
                {
                    RequestToken = "mama",
                    RequestHost = "dns.kursovaya.cv",
                };

                await identifyNode.Process(ctxMama);
                Assert.NotNull(ctxMama.Client);
                Assert.False(ctxMama.Verdict.IsBlocked);

                var ctxGuest = new DnsContext(new QueryReceivedEventArgs(query, TransportProtocol.Https, new IPEndPoint(IPAddress.Parse("1.2.3.4"), 55001)))
                {
                    RequestToken = "guest",
                    RequestHost = "dns.kursovaya.cv",
                };
                await identifyNode.Process(ctxGuest);
                Assert.NotNull(ctxGuest.Client);
                Assert.True(ctxGuest.Verdict.IsBlocked);

                var httpsNode = new DnsHttpsRecordNode
                {
                    UseIngressProxyTargets = false,
                    RequireAuthorizedClient = true,
                    ManualIpv4Hints = ["203.0.113.10"],
                };
                await httpsNode.Process(ctxGuest);
                Assert.Null(ctxGuest.Response);

                await httpsNode.Process(ctxMama);
                Assert.NotNull(ctxMama.Response);
                Assert.IsType<HttpsRecord>(Assert.Single(ctxMama.Response.AnswerRecords));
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
