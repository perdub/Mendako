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
        public async Task DnsEnter_WhenNextIsNull_ReturnsNxDomainAndTxt()
        {
            var enter = new DnsEnter { Next = null };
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
        public async Task GraphManager_LoadFromDb_CreatesOnlyDnsEnter_And_SaveGraphAsync_Persists()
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

                    Assert.Single(graphManager.CurrentGraph.Instances);
                    var enter = Assert.IsType<DnsEnter>(graphManager.CurrentGraph.Enter);
                    Assert.True(graphManager.CurrentGraph.Instances[0].IsEnter);

                    var fallback = new DnsGraphNotConfigured { Message = "PersistedCustomMessage" };
                    enter.Next = fallback;

                    var updatedGraph = new ScriptGraph<DnsScript>(
                        enter,
                        [.. graphManager.CurrentGraph.Instances, new ScriptInstance(fallback)]);

                    await graphManager.SaveGraphAsync(updatedGraph);
                }

                using (var reloadProvider = CreateServiceProvider(tempDbPath))
                {
                    CreateScriptManager(reloadProvider);
                    var reloadedGraphManager = reloadProvider.GetRequiredService<GraphManager<DnsScript>>();

                    await reloadedGraphManager.LoadFromDb();

                    Assert.Equal(2, reloadedGraphManager.CurrentGraph.Instances.Count);
                    var reloadedEnter = Assert.IsType<DnsEnter>(reloadedGraphManager.CurrentGraph.Enter);
                    var reloadedFallback = Assert.IsType<DnsGraphNotConfigured>(reloadedEnter.Next);
                    Assert.Equal("PersistedCustomMessage", reloadedFallback.Message);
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

        public override ValueTask Process(DnsContext dnsContext)
        {
            return ValueTask.CompletedTask;
        }
    }
}
