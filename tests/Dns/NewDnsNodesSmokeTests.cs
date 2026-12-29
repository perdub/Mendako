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
        public void AuthoritativeDns_ServesDynamicAddressSubdomains_Ipv4AndIpv6()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<NetworkInterfaceMonitorService>();
            services.AddSingleton<AuthoritativeDnsStore>();
            using var sp = services.BuildServiceProvider();

            var store = sp.GetRequiredService<AuthoritativeDnsStore>();
            store.UpdateFromZones([
                new DnsZone
                {
                    Name = "example.com",
                    Enabled = true,
                    PrimaryNs = "ns1.example.com",
                    AdminEmail = "hostmaster@example.com",
                    MinimumTtl = 120,
                    Records = [],
                }
            ]);

            // 1. Dotted IPv4 -> A 1.2.3.4
            Assert.True(store.TryResolve(CreateContext("1.2.3.4.address.example.com", RecordType.A), out var v4Resp));
            Assert.Equal(ReturnCode.NoError, v4Resp!.ReturnCode);
            var aRec = Assert.IsType<ARecord>(Assert.Single(v4Resp.AnswerRecords));
            Assert.Equal(System.Net.IPAddress.Parse("1.2.3.4"), aRec.Address);
            Assert.Equal(120, aRec.TimeToLive);

            // 2. Prefix + dotted IPv4 -> A 10.20.30.40
            Assert.True(store.TryResolve(CreateContext("app.10.20.30.40.address.example.com", RecordType.A), out var prefResp));
            Assert.Equal(System.Net.IPAddress.Parse("10.20.30.40"), Assert.IsType<ARecord>(Assert.Single(prefResp!.AnswerRecords)).Address);

            // 3. Dashed IPv4 -> A 5.6.7.8
            Assert.True(store.TryResolve(CreateContext("5-6-7-8.address.example.com", RecordType.A), out var dashV4Resp));
            Assert.Equal(System.Net.IPAddress.Parse("5.6.7.8"), Assert.IsType<ARecord>(Assert.Single(dashV4Resp!.AnswerRecords)).Address);

            // 4. Mismatched family (AAAA for IPv4 address) -> NODATA with SOA
            Assert.True(store.TryResolve(CreateContext("1.2.3.4.address.example.com", RecordType.Aaaa), out var nodataV4));
            Assert.Equal(ReturnCode.NoError, nodataV4!.ReturnCode);
            Assert.Empty(nodataV4.AnswerRecords);
            Assert.Single(nodataV4.AuthorityRecords, r => r.RecordType == RecordType.Soa);

            // 5. Dashed IPv6 -> AAAA 2001:db8::1
            Assert.True(store.TryResolve(CreateContext("2001-db8--1.address.example.com", RecordType.Aaaa), out var v6Resp));
            Assert.Equal(ReturnCode.NoError, v6Resp!.ReturnCode);
            Assert.Equal(System.Net.IPAddress.Parse("2001:db8::1"), Assert.IsType<AaaaRecord>(Assert.Single(v6Resp.AnswerRecords)).Address);

            // 6. Full dashed IPv6 -> AAAA 2a12:bec4:1de0:408::2
            Assert.True(store.TryResolve(CreateContext("v6.2a12-bec4-1de0-408--2.address.example.com", RecordType.Aaaa), out var v6FullResp));
            Assert.Equal(System.Net.IPAddress.Parse("2a12:bec4:1de0:408::2"), Assert.IsType<AaaaRecord>(Assert.Single(v6FullResp!.AnswerRecords)).Address);

            // 7. Invalid address label -> NXDOMAIN
            Assert.True(store.TryResolve(CreateContext("not-an-ip.address.example.com", RecordType.A), out var nxResp));
            Assert.Equal(ReturnCode.NxDomain, nxResp!.ReturnCode);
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
                RequestsPerSecond = 2,
                Burst = 2,
                IPv4PrefixLength = 32,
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

        [Fact]
        public async Task TxtRecord_Utf8AndLongChunking_WorksInAuthoritativeAndWirePatch()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-utf8txt-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddSingleton<NetworkInterfaceMonitorService>();
                services.AddSingleton<AuthoritativeDnsStore>();
                services.AddScoped<DnsZoneRepository>();

                using var sp = services.BuildServiceProvider();
                await using (var scope = sp.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.MigrateAsync();

                    var repo = scope.ServiceProvider.GetRequiredService<DnsZoneRepository>();
                    var zone = await repo.CreateZoneAsync(new UpsertDnsZoneRequest("utf8.example.com", null, null, null, null, null, null, null, true));

                    const string utf8Value = "Привет, мир! Тест UTF-8";
                    var longRussian = new string('я', 160); // 320 UTF-8 bytes (> 255 byte single TXT chunk)

                    await repo.AddRecordAsync(zone.Id, new UpsertDnsRecordRequest("short", DnsRecordKind.Txt, utf8Value, 120, 0, 0, 0, true));
                    await repo.AddRecordAsync(zone.Id, new UpsertDnsRecordRequest("long", DnsRecordKind.Txt, longRussian, 120, 0, 0, 0, true));
                    await repo.AddRecordAsync(zone.Id, new UpsertDnsRecordRequest("quoted", DnsRecordKind.Txt, "\"первый кусок\" \"второй кусок\"", 120, 0, 0, 0, true));

                    var store = sp.GetRequiredService<AuthoritativeDnsStore>();
                    Assert.True(store.TryResolve(CreateContext("short.utf8.example.com", RecordType.Txt), out var shortResp));
                    Assert.True(DnsRecordHelper.TryExtractTxtText(Assert.Single(shortResp!.AnswerRecords), out var decodedShort));
                    Assert.Equal(utf8Value, decodedShort);

                    Assert.True(store.TryResolve(CreateContext("long.utf8.example.com", RecordType.Txt), out var longResp));
                    var longRec = Assert.Single(longResp!.AnswerRecords);
                    Assert.True(DnsRecordHelper.TryExtractTxtParts(longRec, out var longParts));
                    Assert.True(longParts.Count >= 2);
                    Assert.All(longParts, part => Assert.True(System.Text.Encoding.UTF8.GetByteCount(part) <= 255));
                    Assert.Equal(longRussian, string.Concat(longParts));

                    Assert.True(store.TryResolve(CreateContext("quoted.utf8.example.com", RecordType.Txt), out var quotedResp));
                    Assert.True(DnsRecordHelper.TryExtractTxtParts(Assert.Single(quotedResp!.AnswerRecords), out var quotedParts));
                    Assert.Equal(["первый кусок", "второй кусок"], quotedParts);

                    // Simulate an upstream UDP/TCP wire packet returning UTF-8 TXT bytes -> DnsMessage.Parse corrupts -> PatchUtf8TxtRecordsFromWire restores exact UTF-8
                    var rdata = DnsRecordHelper.EncodeTxtWireRdata([utf8Value]);
                    var wirePacket = BuildTxtWireResponse("short.utf8.example.com", rdata);
                    var parsed = DnsMessage.Parse(wirePacket);
                    DnsRecordHelper.PatchUtf8TxtRecordsFromWire(wirePacket, parsed);

                    var patchedRec = Assert.Single(parsed.AnswerRecords);
                    Assert.True(DnsRecordHelper.TryExtractTxtText(patchedRec, out var restoredUtf8));
                    Assert.Equal(utf8Value, restoredUtf8);
                }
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
        public async Task DnsSwitch_RoutesSelectedBranch_AndLivePersistsAcrossReload()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-switch-{Guid.NewGuid():N}.db");
            try
            {
                var branchA = new StubTxtUpstreamScript { Id = Guid.NewGuid(), Text = "from-a" };
                var branchB = new StubTxtUpstreamScript { Id = Guid.NewGuid(), Text = "from-b" };
                var branchC = new StubTxtUpstreamScript { Id = Guid.NewGuid(), Text = "from-c" };
                var bypass = new StubTxtUpstreamScript { Id = Guid.NewGuid(), Text = "from-bypass" };

                var sw = new DnsSwitch
                {
                    Id = Guid.NewGuid(),
                    ActiveBranch = SwitchPosition.BranchA,
                    BranchA = branchA,
                    BranchB = branchB,
                    BranchC = branchC,
                    Next = bypass,
                };

                var ctxA = CreateContext("sw.example.com", RecordType.Txt);
                await sw.Process(ctxA);
                Assert.Equal("from-a", Assert.IsType<ARSoft.Tools.Net.Dns.TxtRecord>(Assert.Single(ctxA.Response!.AnswerRecords)).TextData);

                sw.ActiveBranch = SwitchPosition.BranchB;
                var ctxB = CreateContext("sw.example.com", RecordType.Txt);
                await sw.Process(ctxB);
                Assert.Equal("from-b", Assert.IsType<ARSoft.Tools.Net.Dns.TxtRecord>(Assert.Single(ctxB.Response!.AnswerRecords)).TextData);

                sw.ActiveBranch = SwitchPosition.BranchC;
                var ctxC = CreateContext("sw.example.com", RecordType.Txt);
                await sw.Process(ctxC);
                Assert.Equal("from-c", Assert.IsType<ARSoft.Tools.Net.Dns.TxtRecord>(Assert.Single(ctxC.Response!.AnswerRecords)).TextData);

                sw.ActiveBranch = SwitchPosition.Bypass;
                var ctxBypass = CreateContext("sw.example.com", RecordType.Txt);
                await sw.Process(ctxBypass);
                Assert.Equal("from-bypass", Assert.IsType<ARSoft.Tools.Net.Dns.TxtRecord>(Assert.Single(ctxBypass.Response!.AnswerRecords)).TextData);

                // Verify GraphManager live switch updates in-memory node AND persists in SQLite
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddSingleton<NetworkInterfaceMonitorService>();
                services.AddSingleton<AuthoritativeDnsStore>();
                services.AddSingleton<DomainListStore>();
                services.AddSingleton<DnsClientStore>();
                services.AddSingleton<ScriptCompiler>();
                services.AddSingleton<ScriptManager<DnsScript>>();
                services.AddSingleton<GraphManager<DnsScript>>();

                using var sp = services.BuildServiceProvider();
                await using (var scope = sp.CreateAsyncScope())
                {
                    await scope.ServiceProvider.GetRequiredService<AppContext>().Database.MigrateAsync();
                }

                sp.GetRequiredService<ScriptManager<DnsScript>>().FindAllPlugins();
                var gm = sp.GetRequiredService<GraphManager<DnsScript>>();
                await gm.LoadFromDb();

                var enterId = Guid.NewGuid();
                var switchId = Guid.NewGuid();
                var activePropJson = System.Text.Json.JsonSerializer.SerializeToElement("BranchA");
                var req = new SavePipelineGraphRequest(
                    EnterId: enterId,
                    Nodes:
                    [
                        new SavePipelineNodeDto(
                            enterId,
                            typeof(DnsEnter).FullName!,
                            new GraphObjectDto("Enter", 0, 0, null),
                            new Dictionary<string, System.Text.Json.JsonElement?>(),
                            new Dictionary<string, Guid?> { ["Next"] = switchId }),
                        new SavePipelineNodeDto(
                            switchId,
                            typeof(DnsSwitch).FullName!,
                            new GraphObjectDto("Manual Switch", 240, 0, null),
                            new Dictionary<string, System.Text.Json.JsonElement?> { ["ActiveBranch"] = activePropJson },
                            new Dictionary<string, Guid?>()),
                    ]);

                var builtGraph = PipelineGraphMapper.FromSaveRequest("dns", gm.CurrentGraph.Id, req, sp.GetRequiredService<ScriptManager<DnsScript>>());
                await gm.SaveGraphAsync(builtGraph);

                var liveSwitch = Assert.IsType<DnsSwitch>(gm.CurrentGraph.Instances.Single(i => i.Id == switchId).Script);
                Assert.Equal(SwitchPosition.BranchA, liveSwitch.ActiveBranch);

                await gm.SetLivePropertyAsync("dns", switchId, "ActiveBranch", "BranchC");
                Assert.Equal(SwitchPosition.BranchC, liveSwitch.ActiveBranch);

                await gm.LoadFromDb();
                var reloadedSwitch = Assert.IsType<DnsSwitch>(gm.CurrentGraph.Instances.Single(i => i.Id == switchId).Script);
                Assert.Equal(SwitchPosition.BranchC, reloadedSwitch.ActiveBranch);

                // Verify property DTO exposes ShowOnNode & Live metadata for generic card rendering
                var graphDto = PipelineGraphMapper.ToGraphDto(gm.CurrentGraph);
                var switchDto = graphDto.Nodes.Single(n => n.Id == switchId);
                var activeProp = switchDto.Properties.Single(p => p.Key == "ActiveBranch");
                Assert.True(activeProp.ShowOnNode);
                Assert.True(activeProp.Live);
                Assert.Equal("enum", activeProp.Kind);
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

        private static byte[] BuildTxtWireResponse(string domain, byte[] txtRdata)
        {
            var packet = new List<byte>(64)
            {
                0x12, 0x34, // ID
                0x81, 0x80, // QR=1 RD=1 RA=1
                0x00, 0x01, // QDCOUNT=1
                0x00, 0x01, // ANCOUNT=1
                0x00, 0x00,
                0x00, 0x00,
            };

            static void AppendQName(List<byte> buf, string name)
            {
                foreach (var label in name.TrimEnd('.').Split('.'))
                {
                    var bytes = System.Text.Encoding.ASCII.GetBytes(label);
                    buf.Add((byte)bytes.Length);
                    buf.AddRange(bytes);
                }
                buf.Add(0x00);
            }

            AppendQName(packet, domain);
            packet.AddRange(new byte[] { 0x00, 0x10, 0x00, 0x01 }); // QTYPE=TXT, QCLASS=IN

            // Answer pointer to offset 12 (0xC00C)
            packet.AddRange(new byte[] { 0xC0, 0x0C });
            packet.AddRange(new byte[] { 0x00, 0x10, 0x00, 0x01 }); // TYPE=TXT, CLASS=IN
            packet.AddRange(new byte[] { 0x00, 0x00, 0x00, 0x3C }); // TTL=60
            packet.Add((byte)(txtRdata.Length >> 8));
            packet.Add((byte)(txtRdata.Length & 0xFF));
            packet.AddRange(txtRdata);
            return packet.ToArray();
        }
    }
}
