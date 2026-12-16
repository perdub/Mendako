using System.Net;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Data;
using Mendako.Dns;
using Mendako.DTOs;
using Mendako.Models;
using Mendako.Repositories;
using Mendako.Scripts;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AppContext = Mendako.AppContext;

namespace tests.Dns
{
    public class NewDnsNodesSmokeTests
    {
        [Fact]
        public async Task Routing_MultiRecordResponse_And_TtlManager_WorkTogether()
        {
            var route = new DnsRoute
            {
                _Regex = "(?i)\\.local\\.test$",
            };
            var typeRoute = new DnsRecordTypeRoute
            {
                RecordTypes = [RecordType.A],
            };
            var multiResp = new DnsResponseGenerator
            {
                Mode = ResponseGenerationMode.Records,
                Records = ["A 10.0.0.1 300", "A 10.0.0.2 300", "AAAA ::1 300"],
                MatchQuestionType = true,
            };
            var ttlMgr = new DnsTtlManager { MaxTtl = 60 };

            route.Next = typeRoute;
            typeRoute.Next = ttlMgr;
            ttlMgr.Next = multiResp;

            await route.Init();
            await typeRoute.Init();

            var ctx = CreateContext("App.Local.Test", RecordType.A);
            await route.Process(ctx);

            Assert.NotNull(ctx.Response);
            Assert.Equal(2, ctx.Response.AnswerRecords.Count);
            Assert.All(ctx.Response.AnswerRecords, r =>
            {
                Assert.Equal(RecordType.A, r.RecordType);
                Assert.Equal(60, r.TimeToLive);
                Assert.Equal("App.Local.Test.", r.Name.ToString());
            });
        }

        [Fact]
        public async Task AuthoritativeDns_ServesWildcardsSoaInterfaceIp_AndAcmeTxtLifecycle()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-authz-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={tempDbPath}"));
                services.AddSingleton<NetworkInterfaceMonitorService>();
                services.AddSingleton<AuthoritativeDnsStore>();
                services.AddScoped<DnsZoneRepository>();

                using var sp = services.BuildServiceProvider();
                await using (var scope = sp.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.MigrateAsync();

                    var repo = scope.ServiceProvider.GetRequiredService<DnsZoneRepository>();
                    var zone = await repo.CreateZoneAsync(new UpsertDnsZoneRequest("dns.example.com", null, null, null, null, null, null, 60));
                    await repo.AddRecordAsync(zone.Id, new UpsertDnsRecordRequest("*", DnsRecordKind.A, "198.51.100.10", 120));
                    await repo.AddRecordAsync(zone.Id, new UpsertDnsRecordRequest("host", DnsRecordKind.InterfaceA, "auto", 60));

                    var challengeId = await repo.AddAcmeChallengeTxtAsync("*.dns.example.com", "digest-token-123", 30);

                    var node = new DnsAuthoritativeServer(sp.GetRequiredService<AuthoritativeDnsStore>());
                    await node.Init();

                    var txtCtx = CreateContext("_acme-challenge.dns.example.com", RecordType.Txt);
                    await node.Process(txtCtx);
                    Assert.True(txtCtx.Response?.IsAuthoritiveAnswer);
                    var txt = Assert.IsType<ARSoft.Tools.Net.Dns.TxtRecord>(Assert.Single(txtCtx.Response!.AnswerRecords));
                    Assert.Equal("digest-token-123", txt.TextData);

                    var wildCtx = CreateContext("Random.Sub.dns.example.com", RecordType.A);
                    await node.Process(wildCtx);
                    var a = Assert.IsType<ARecord>(Assert.Single(wildCtx.Response!.AnswerRecords));
                    Assert.Equal(IPAddress.Parse("198.51.100.10"), a.Address);
                    Assert.Equal("Random.Sub.dns.example.com.", a.Name.ToString());

                    var soaCtx = CreateContext("dns.example.com", RecordType.Soa);
                    await node.Process(soaCtx);
                    Assert.IsType<SoaRecord>(Assert.Single(soaCtx.Response!.AnswerRecords));

                    await repo.RemoveAcmeChallengeTxtAsync(challengeId);

                    var removedCtx = CreateContext("_acme-challenge.dns.example.com", RecordType.Txt);
                    await node.Process(removedCtx);
                    Assert.Equal(ReturnCode.NoError, removedCtx.Response?.ReturnCode);
                    Assert.Empty(removedCtx.Response!.AnswerRecords);
                    Assert.Single(removedCtx.Response!.AuthorityRecords, r => r.RecordType == RecordType.Soa);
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
        public async Task DnsCacheNode_CachesPreserves0x20_AndUsesOptimisticFailSafe()
        {
            using var cacheNode = new DnsCacheNode(NullLogger<DnsCacheNode>.Instance)
            {
                MinTtlSeconds = 1,
                MaxTtlSeconds = 60,
                OptimisticEnabled = true,
                StaleServedTtlSeconds = 3,
                AutoRefreshHotEnabled = false,
            };

            var downstream = new StubUpstreamScript { Ttl = 1, FailNow = false };
            cacheNode.Next = downstream;
            await cacheNode.Init();

            var ctx1 = CreateContext("CaChEd.ExAmPlE", RecordType.A);
            await cacheNode.Process(ctx1);
            Assert.Equal(1, downstream.Calls);
            Assert.Equal("CaChEd.ExAmPlE.", ctx1.Response!.AnswerRecords[0].Name.ToString());

            // Second call hits cache with different 0x20 casing
            var ctx2 = CreateContext("cached.example", RecordType.A);
            await cacheNode.Process(ctx2);
            Assert.Equal(1, downstream.Calls);
            Assert.Equal("cached.example.", ctx2.Response!.AnswerRecords[0].Name.ToString());

            // Expire TTL then fail upstream -> FailSafe returns stale cached answer!
            await Task.Delay(1200);
            downstream.FailNow = true;
            var ctx3 = CreateContext("CACHED.EXAMPLE", RecordType.A);
            await cacheNode.Process(ctx3);
            Assert.Equal(ReturnCode.NoError, ctx3.Response?.ReturnCode);
            Assert.Single(ctx3.Response!.AnswerRecords);
        }

        [Fact]
        public async Task DnsUpstreamEndpoint_ParsesSupportedProtocolsWithoutNetworkOnIpTargets()
        {
            var udp = await DnsUpstreamEndpoint.CreateAsync("udp://1.1.1.1:53", 1000);
            var tls = await DnsUpstreamEndpoint.CreateAsync("tls://1.1.1.1:853", 1000);
            var quic = await DnsUpstreamEndpoint.CreateAsync("quic://1.1.1.1:853", 1000);
            var doh = await DnsUpstreamEndpoint.CreateAsync("https://1.1.1.1/dns-query", 1000);

            Assert.NotNull(udp.Client);
            Assert.NotNull(tls.Client);
            Assert.NotNull(quic.Client);
            Assert.NotNull(doh.Client);
        }

        [Fact]
        public async Task AntiAmplification_UpgradesOnlyOversizedUdpResponses()
        {
            var smallUpstream = new StubTxtUpstreamScript { Text = "hello" };
            var largeUpstream = new StubTxtUpstreamScript { Text = new string('x', 150) };

            var node = new QualityOfLifeScripts
            {
                MaxUdpResponseBytes = 100,
                ForceTcpOnAnyOrDnsKey = true,
                Next = smallUpstream,
            };

            var smallCtx = CreateUdpContext("dns.example.com", RecordType.Txt, dnsSecOk: true);
            await node.Process(smallCtx);
            Assert.False(smallCtx.Response?.IsTruncated);
            Assert.Single(smallCtx.Response!.AnswerRecords);

            node.Next = largeUpstream;
            var largeCtx = CreateUdpContext("dns.example.com", RecordType.Txt, dnsSecOk: true);
            await node.Process(largeCtx);
            Assert.True(largeCtx.Response?.IsTruncated);
            Assert.Empty(largeCtx.Response!.AnswerRecords);
        }

        [Fact]
        public async Task RateLimitNode_ThrottlesExcessRequestsAndRestores0x20Casing()
        {
            var upstream = new StubUpstreamScript();
            var limiter = new DnsRateLimitNode
            {
                RequestsPerWindow = 2,
                WindowSeconds = 60,
                Scope = RateLimitScope.ClientIp,
                Action = RateLimitAction.Refuse,
                IgnoreLoopback = false,
                Next = upstream,
            };

            var ip = IPAddress.Parse("198.51.100.42");
            for (var i = 0; i < 2; i++)
            {
                var okCtx = CreateUdpContext("CaSe.ExAmPlE", RecordType.A, remoteIp: ip);
                await limiter.Process(okCtx);
                Assert.Equal(ReturnCode.NoError, okCtx.Response?.ReturnCode);
            }

            var blockedCtx = CreateUdpContext("CaSe.ExAmPlE", RecordType.A, remoteIp: ip);
            await limiter.Process(blockedCtx);
            Assert.Equal(ReturnCode.Refused, blockedCtx.Response?.ReturnCode);
            Assert.Equal(2, upstream.Calls);

            // Verify RestoreQuestionCasing restores mixed casing even from lowercase response
            var req = new DnsMessage { TransactionID = 1 };
            req.Questions.Add(new DnsQuestion(DomainName.Parse("DNs.KURSOvaYa.cV."), RecordType.Txt, RecordClass.INet));
            var resp = new DnsMessage { TransactionID = 1 };
            resp.Questions.Add(new DnsQuestion(DomainName.Parse("dns.kursovaya.cv."), RecordType.Txt, RecordClass.INet));
            resp.AnswerRecords.Add(new ARSoft.Tools.Net.Dns.TxtRecord(DomainName.Parse("dns.kursovaya.cv."), 60, "hello"));
            DnsRecordHelper.RestoreQuestionCasing(req, resp);
            Assert.Equal("DNs.KURSOvaYa.cV.", resp.Questions[0].Name.ToString());
            Assert.Equal("DNs.KURSOvaYa.cV.", resp.AnswerRecords[0].Name.ToString());
        }

        [Fact]
        public async Task RecursiveResolver_InitializesPlainAndDnsSecModes_AndInvokesFallbackOnFailure()
        {
            var fallback = new StubUpstreamScript { Ttl = 120 };
            var recursive = new DnsRecursiveResolver(Microsoft.Extensions.Logging.Abstractions.NullLogger<DnsRecursiveResolver>.Instance)
            {
                ValidateDnsSec = false,
                QueryTimeoutMs = 200,
                MaxReferrals = 4,
                CustomRootHints = ["127.0.0.1"],
                Fallback = fallback,
            };

            await recursive.Init();
            var ctxPlain = CreateContext("example.com", RecordType.A);
            await recursive.Process(ctxPlain);

            Assert.Equal(1, fallback.Calls);
            Assert.Equal(ReturnCode.NoError, ctxPlain.Response?.ReturnCode);

            recursive.ValidateDnsSec = true;
            await recursive.Init();
            recursive.Fallback = null;

            var ctxSecFail = CreateContext("example.com", RecordType.A);
            await recursive.Process(ctxSecFail);
            Assert.Equal(ReturnCode.ServerFailure, ctxSecFail.Response?.ReturnCode);
        }

        private static DnsContext CreateContext(string domain, RecordType type)
        {
            var msg = new DnsMessage { TransactionID = 77 };
            msg.Questions.Add(new DnsQuestion(DomainName.Parse(domain), type, RecordClass.INet));
            return new DnsContext { Request = msg };
        }

        private static DnsContext CreateUdpContext(string domain, RecordType type, bool dnsSecOk = false, IPAddress? remoteIp = null)
        {
            var msg = new DnsMessage { TransactionID = 88, IsEDnsEnabled = true, IsDnsSecOk = dnsSecOk };
            msg.Questions.Add(new DnsQuestion(DomainName.Parse(domain), type, RecordClass.INet));
            return new DnsContext(new QueryReceivedEventArgs(
                msg,
                TransportProtocol.Udp,
                new IPEndPoint(remoteIp ?? IPAddress.Parse("192.0.2.10"), 53000)));
        }

        private sealed class StubTxtUpstreamScript : DnsScript
        {
            public string Text { get; set; } = "hello";

            public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
            {
                var resp = dnsContext.CreateResponse(ReturnCode.NoError);
                resp.AnswerRecords.Add(new ARSoft.Tools.Net.Dns.TxtRecord(dnsContext.Request.Questions[0].Name, 60, Text));
                dnsContext.Response = resp;
                return ValueTask.CompletedTask;
            }
        }

        private sealed class StubUpstreamScript : DnsScript
        {
            public int Calls { get; private set; }
            public int Ttl { get; set; } = 60;
            public bool FailNow { get; set; }

            public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
            {
                Calls++;
                if (FailNow)
                {
                    dnsContext.Response = dnsContext.CreateResponse(ReturnCode.ServerFailure);
                    return ValueTask.CompletedTask;
                }

                var resp = dnsContext.CreateResponse(ReturnCode.NoError);
                resp.AnswerRecords.Add(new ARecord(dnsContext.Request.Questions[0].Name, Ttl, IPAddress.Parse("93.184.216.34")));
                dnsContext.Response = resp;
                return ValueTask.CompletedTask;
            }
        }
    }
}
