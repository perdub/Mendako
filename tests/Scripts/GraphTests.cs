using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Models;
using Mendako.Scripts;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AppContext = Mendako.AppContext;

namespace tests.Scripts
{
    public class GraphTests
    {
        [Fact]
        public void SerializeGraph_And_DeserializeGraph_PreservesMultiOutputDiamondAndCycles()
        {
            using var provider = CreateServiceProvider();
            var scriptManager = CreateScriptManager(provider);

            var enter = new DnsEnter();
            var branch = new BranchTestScript { Label = "branch-node" };
            var alt = new BranchTestScript { Label = "alt-node" };
            var shared = new BranchTestScript { Label = "shared-node" };

            enter.Next = branch;
            branch.Next = shared;
            branch.Fallback = alt;
            alt.Next = shared;
            shared.Next = branch;

            var branchInstance = new ScriptInstance(branch)
            {
                graphObject = new GraphObject
                {
                    VisibleName = "Branch Node",
                    Position = new Position { X = 120, Y = 240 },
                },
            };

            var graph = new ScriptGraph<DnsScript>(enter, [branchInstance]);

            var serialized = scriptManager.SerializeGraph(graph);

            Assert.Equal(4, serialized.Count);
            Assert.Equal(4, graph.Instances.Count);

            var enterInstances = serialized.Where(instance => instance.IsEnter).ToList();
            Assert.Single(enterInstances);
            Assert.Equal(enter.Id, enterInstances[0].Id);

            var serializedBranch = Assert.Single(serialized, instance => instance.Id == branch.Id);
            Assert.Equal("Branch Node", serializedBranch.graphObject.VisibleName);
            Assert.Equal(120, serializedBranch.graphObject.Position.X);
            Assert.Equal(240, serializedBranch.graphObject.Position.Y);
            Assert.Contains(shared.Id.ToString(), serializedBranch.SerializedValues, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(alt.Id.ToString(), serializedBranch.SerializedValues, StringComparison.OrdinalIgnoreCase);

            var serializedEnter = Assert.Single(serialized, instance => instance.Id == enter.Id);
            Assert.Contains(branch.Id.ToString(), serializedEnter.SerializedValues, StringComparison.OrdinalIgnoreCase);

            var serializedAlt = Assert.Single(serialized, instance => instance.Id == alt.Id);
            Assert.Contains(shared.Id.ToString(), serializedAlt.SerializedValues, StringComparison.OrdinalIgnoreCase);

            var serializedShared = Assert.Single(serialized, instance => instance.Id == shared.Id);
            Assert.Contains(branch.Id.ToString(), serializedShared.SerializedValues, StringComparison.OrdinalIgnoreCase);

            var restored = scriptManager.DeserializeGraph(serialized);

            var restoredEnter = Assert.IsType<DnsEnter>(restored.Enter);
            Assert.Equal(enter.Id, restoredEnter.Id);

            var restoredBranch = Assert.IsType<BranchTestScript>(restoredEnter.Next);
            var restoredShared = Assert.IsType<BranchTestScript>(restoredBranch.Next);
            var restoredAlt = Assert.IsType<BranchTestScript>(restoredBranch.Fallback);

            Assert.Equal(branch.Id, restoredBranch.Id);
            Assert.Equal("branch-node", restoredBranch.Label);
            Assert.Equal(alt.Id, restoredAlt.Id);
            Assert.Equal("alt-node", restoredAlt.Label);
            Assert.Equal(shared.Id, restoredShared.Id);
            Assert.Equal("shared-node", restoredShared.Label);

            Assert.Same(restoredShared, restoredAlt.Next);
            Assert.Same(restoredBranch, restoredShared.Next);

            var reachable = restored.GetReachableNodes();
            Assert.Equal(4, reachable.Count);
            Assert.Equal(4, reachable.Select(node => node.Id).Distinct().Count());
        }

        [Fact]
        public async Task DnsEnter_WithDefaultNotConfiguredNext_ReturnsNxDomainAndTxt()
        {
            var enter = new DnsEnter { Next = new DnsGraphNotConfigured() };
            var context = CreateQueryContext("example.com", RecordType.A, RecordClass.INet);

            await enter.Process(context);

            Assert.NotNull(context.Response);
            Assert.Equal(ReturnCode.NxDomain, context.Response.ReturnCode);

            var txtRecord = Assert.Single(context.Response.AnswerRecords.OfType<TxtRecord>());
            Assert.Equal("GraphNotConfiguredYet", txtRecord.TextData);
        }

        [Fact]
        public async Task DnsGraphNotConfigured_UsesCustomMessage()
        {
            var node = new DnsGraphNotConfigured { Message = "CustomUnconfiguredMessage" };
            var context = CreateQueryContext("example.org", RecordType.Aaaa, RecordClass.INet);

            await node.Process(context);

            Assert.NotNull(context.Response);
            Assert.Equal(ReturnCode.NxDomain, context.Response.ReturnCode);

            var txtRecord = Assert.Single(context.Response.AnswerRecords.OfType<TxtRecord>());
            Assert.Equal("CustomUnconfiguredMessage", txtRecord.TextData);
        }

        [Fact]
        public async Task GraphManager_LoadFromDb_CreatesDefaultTwoNodes_And_SaveGraphAsync_Persists()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-graph-tests-{Guid.NewGuid():N}.db");

            try
            {
                using (var provider = CreateServiceProvider(tempDbPath))
                {
                    await using (var scope = provider.CreateAsyncScope())
                    {
                        var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                        await db.Database.EnsureCreatedAsync();
                    }

                    CreateScriptManager(provider);
                    var graphManager = provider.GetRequiredService<GraphManager<DnsScript>>();

                    await graphManager.LoadFromDb();

                    Assert.Equal("dns", graphManager.CurrentGraph.Name);
                    Assert.Equal(5, graphManager.CurrentGraph.Instances.Count);
                    var enter = Assert.IsType<DnsEnter>(graphManager.CurrentGraph.Enter);
                    var antiAmp = Assert.IsType<QualityOfLifeScripts>(enter.Next);
                    var auth = Assert.IsType<DnsAuthoritativeServer>(antiAmp.Next);
                    var cache = Assert.IsType<DnsCacheNode>(auth.Fallback);
                    var upstream = Assert.IsType<DnsMultiUpstream>(cache.Next);
                    Assert.Contains("tls://1.1.1.1", upstream.Upstreams);
                    Assert.Contains("https://cloudflare-dns.com/dns-query", upstream.Upstreams);
                    Assert.Single(graphManager.CurrentGraph.Instances, i => i.IsEnter);

                    antiAmp.MaxUdpResponseBytes = 256;

                    await graphManager.SaveGraphAsync(graphManager.CurrentGraph);
                }

                using (var reloadProvider = CreateServiceProvider(tempDbPath))
                {
                    CreateScriptManager(reloadProvider);
                    var reloadedGraphManager = reloadProvider.GetRequiredService<GraphManager<DnsScript>>();

                    await reloadedGraphManager.LoadFromDb();

                    Assert.Equal("dns", reloadedGraphManager.CurrentGraph.Name);
                    Assert.Equal(5, reloadedGraphManager.CurrentGraph.Instances.Count);
                    var reloadedEnter = Assert.IsType<DnsEnter>(reloadedGraphManager.CurrentGraph.Enter);
                    var reloadedAntiAmp = Assert.IsType<QualityOfLifeScripts>(reloadedEnter.Next);
                    Assert.Equal(256, reloadedAntiAmp.MaxUdpResponseBytes);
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
        public async Task GraphManager_IsolatesByPipelineGraph_AndPreservesOtherGraphsInDb()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-graph-tests-{Guid.NewGuid():N}.db");

            try
            {
                var dnsGraphEntity = new PipelineGraph
                {
                    Name = "dns",
                    ScriptType = typeof(DnsScript).FullName!,
                };
                var otherGraphEntity = new PipelineGraph
                {
                    Name = "other",
                    ScriptType = typeof(OtherScript).FullName!,
                };

                var dnsNode = new DnsGraphNotConfigured { Message = "InitialDnsMessage" };
                var otherNode = new OtherScript { Note = "PreserveMe" };
                var otherInstance = new ScriptInstance(otherNode)
                {
                    PipelineGraphId = otherGraphEntity.Id,
                    SerializedValues = "{\"Note\":\"PreserveMe\"}",
                    graphObject = new GraphObject
                    {
                        VisibleName = "Other Node",
                        Position = new Position { X = 42, Y = 84 },
                    },
                };

                using (var provider = CreateServiceProvider(tempDbPath))
                {
                    var scriptManager = CreateScriptManager(provider);
                    var dnsInstance = new ScriptInstance(dnsNode)
                    {
                        PipelineGraphId = dnsGraphEntity.Id,
                        SerializedValues = scriptManager.SerializeScript(dnsNode),
                    };

                    await using (var scope = provider.CreateAsyncScope())
                    {
                        var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                        await db.Database.EnsureCreatedAsync();
                        db.PipelineGraphs.AddRange(dnsGraphEntity, otherGraphEntity);
                        db.ScriptInstances.AddRange(dnsInstance, otherInstance);
                        await db.SaveChangesAsync();
                    }

                    var graphManager = provider.GetRequiredService<GraphManager<DnsScript>>();
                    await graphManager.LoadFromDb("dns");

                    var loadedInstance = Assert.Single(graphManager.CurrentGraph.Instances);
                    Assert.Equal(dnsInstance.Id, loadedInstance.Id);
                    Assert.Equal(dnsGraphEntity.Id, loadedInstance.PipelineGraphId);
                    var loadedDns = Assert.IsType<DnsGraphNotConfigured>(loadedInstance.Script);
                    Assert.Equal("InitialDnsMessage", loadedDns.Message);

                    var newEnter = new DnsEnter();
                    var updatedGraph = new ScriptGraph<DnsScript>("dns", newEnter, [new ScriptInstance(newEnter)]);
                    await graphManager.SaveGraphAsync(updatedGraph);

                    await using (var verifyScope = provider.CreateAsyncScope())
                    {
                        var db = verifyScope.ServiceProvider.GetRequiredService<AppContext>();
                        var graphs = await db.PipelineGraphs.AsNoTracking().ToListAsync();
                        var rows = await db.ScriptInstances.AsNoTracking().ToListAsync();

                        Assert.Equal(2, graphs.Count);
                        Assert.Equal(2, rows.Count);
                        var preservedOther = Assert.Single(rows, row => row.Id == otherInstance.Id);
                        Assert.Equal(otherGraphEntity.Id, preservedOther.PipelineGraphId);
                        Assert.Equal(typeof(OtherScript).FullName, preservedOther.FullName);
                        Assert.Equal("{\"Note\":\"PreserveMe\"}", preservedOther.SerializedValues);
                        Assert.Equal("Other Node", preservedOther.graphObject.VisibleName);
                        Assert.Equal(42, preservedOther.graphObject.Position.X);
                        Assert.Equal(84, preservedOther.graphObject.Position.Y);

                        var savedEnter = Assert.Single(rows, row => row.Id == newEnter.Id);
                        Assert.Equal(dnsGraphEntity.Id, savedEnter.PipelineGraphId);
                        Assert.Equal(typeof(DnsEnter).FullName, savedEnter.FullName);
                        Assert.True(savedEnter.IsEnter);
                    }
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
        public async Task GraphManager_SupportsMultipleNamedGraphsOfSameScriptType()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-graph-tests-{Guid.NewGuid():N}.db");

            try
            {
                using var provider = CreateServiceProvider(tempDbPath);
                await using (var scope = provider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.EnsureCreatedAsync();
                }

                CreateScriptManager(provider);
                var graphManager = provider.GetRequiredService<GraphManager<DnsScript>>();

                var primaryEnter = new DnsEnter();
                var primaryFallback = new DnsGraphNotConfigured { Message = "PrimaryDns" };
                primaryEnter.Next = primaryFallback;
                await graphManager.SaveGraphAsync(new ScriptGraph<DnsScript>("dns", primaryEnter, [new ScriptInstance(primaryEnter), new ScriptInstance(primaryFallback)]));

                var guestEnter = new DnsEnter();
                var guestFallback = new DnsGraphNotConfigured { Message = "GuestDns" };
                guestEnter.Next = guestFallback;
                await graphManager.SaveGraphAsync(new ScriptGraph<DnsScript>("dns-guest", guestEnter, [new ScriptInstance(guestEnter), new ScriptInstance(guestFallback)]));

                var loadedPrimary = await graphManager.LoadFromDb("dns");
                var loadedGuest = await graphManager.LoadFromDb("dns-guest");

                Assert.NotEqual(loadedPrimary.Id, loadedGuest.Id);
                Assert.Equal("PrimaryDns", Assert.IsType<DnsGraphNotConfigured>(Assert.IsType<DnsEnter>(loadedPrimary.Enter).Next).Message);
                Assert.Equal("GuestDns", Assert.IsType<DnsGraphNotConfigured>(Assert.IsType<DnsEnter>(loadedGuest.Enter).Next).Message);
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
        public void DeserializeGraph_SkipsNonMatchingScriptInstances()
        {
            using var provider = CreateServiceProvider();
            var scriptManager = CreateScriptManager(provider);

            var enter = new DnsEnter();
            var dnsInstance = new ScriptInstance(enter)
            {
                IsEnter = true,
                SerializedValues = scriptManager.SerializeScript(enter),
            };
            var otherNode = new OtherScript { Note = "SkipMe" };
            var otherInstance = new ScriptInstance(otherNode)
            {
                SerializedValues = "{\"Note\":\"SkipMe\"}",
            };

            var graph = scriptManager.DeserializeGraph([dnsInstance, otherInstance]);

            var loaded = Assert.Single(graph.Instances);
            Assert.Equal(dnsInstance.Id, loaded.Id);
            var restoredEnter = Assert.IsType<DnsEnter>(graph.Enter);
            Assert.Equal(enter.Id, restoredEnter.Id);
        }

        [Fact]
        public async Task GraphManager_VersioningDraftAndRollback_WorksCorrectly()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-graphver-{Guid.NewGuid():N}.db");

            try
            {
                using var provider = CreateServiceProvider(tempDbPath);
                await using (var scope = provider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.EnsureCreatedAsync();
                }

                CreateScriptManager(provider);
                var graphManager = provider.GetRequiredService<GraphManager<DnsScript>>();

                var initial = await graphManager.LoadFromDb("dns");
                Assert.Equal(5, initial.Instances.Count);

                var enter2 = new DnsEnter();
                var tail2 = new DnsGraphNotConfigured { Message = "VersionTwoMessage" };
                enter2.Next = tail2;
                await graphManager.SaveGraphAsync(
                    new ScriptGraph<DnsScript>("dns", enter2, [new ScriptInstance(enter2), new ScriptInstance(tail2)]),
                    versionNote: "Second version",
                    switchToExistingVersionId: null);

                await graphManager.SaveDraftAsync("dns", "{\"nodes\":[]}");

                var (activeVersionId, draftJson, versions) = await graphManager.GetVersionsAsync("dns");
                Assert.Equal(2, versions.Count);
                Assert.Equal("{\"nodes\":[]}", draftJson);
                var v2 = versions.Single(v => v.Version.VersionNumber == 2);
                var v1 = versions.Single(v => v.Version.VersionNumber == 1);
                Assert.Equal(v2.Version.Id, activeVersionId);
                Assert.Equal("Second version", v2.Version.Note);

                var rolledBack = await graphManager.RollbackToVersionAsync("dns", v1.Version.Id);
                var restoredAntiAmp = Assert.IsType<QualityOfLifeScripts>(Assert.IsType<DnsEnter>(rolledBack.Enter).Next);
                Assert.Equal(100, restoredAntiAmp.MaxUdpResponseBytes);

                var (afterActiveId, afterDraft, afterVersions) = await graphManager.GetVersionsAsync("dns");
                Assert.Equal(v1.Version.Id, afterActiveId);
                Assert.Null(afterDraft);
                Assert.Equal(2, afterVersions.Count);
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

        private static ServiceProvider CreateServiceProvider(string? dbPath = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<ScriptManager<DnsScript>>();

            if (dbPath is not null)
            {
                services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={dbPath}"));
                services.AddSingleton<GraphManager<DnsScript>>();
            }

            return services.BuildServiceProvider();
        }

        private static ScriptManager<DnsScript> CreateScriptManager(IServiceProvider provider)
        {
            var scriptManager = provider.GetRequiredService<ScriptManager<DnsScript>>();
            scriptManager.FindAllPlugins();
            return scriptManager;
        }

        private static DnsContext CreateQueryContext(string domainName, RecordType recordType, RecordClass recordClass)
        {
            var request = new DnsMessage();
            request.Questions.Add(new DnsQuestion(DomainName.Parse(domainName), recordType, recordClass));
            return new DnsContext { Request = request };
        }
    }

    internal sealed class BranchTestScript : DnsScript
    {
        [Property(Name = "fallback-node", Description = "Fallback link to the next node.")]
        public DnsScript? Fallback { get; set; }

        [Property(Name = "label", Description = "Custom branch label.")]
        public string Label { get; set; } = string.Empty;

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class OtherScript : Script
    {
        [Property(Name = "note", Description = "Note for non-DNS script.")]
        public string Note { get; set; } = string.Empty;
    }
}
