using System.Text.Json;
using Mendako.DTOs;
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
    public class PipelineGraphMapperTests
    {
        [Fact]
        public void NodeColor_BitwisePackingAndHexConversion_RoundTrips()
        {
            var color = new NodeColor(0x3B, 0x82, 0xF6);

            Assert.Equal((byte)0x3B, color.R);
            Assert.Equal((byte)0x82, color.G);
            Assert.Equal((byte)0xF6, color.B);
            Assert.Equal(0x3B82F6u, color.Value);
            Assert.Equal("#3B82F6", color.ToHex());

            Assert.True(NodeColor.TryFromHex("#3b82f6", out var parsed));
            Assert.Equal(color, parsed);
            Assert.False(NodeColor.TryFromHex("not-a-hex", out _));
        }

        [Fact]
        public async Task SavePipeline_MapperAndGraphManager_PersistArraysColorsAndLinks()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-mapper-tests-{Guid.NewGuid():N}.db");

            try
            {
                using var provider = CreateServiceProvider(tempDbPath);
                await using (var scope = provider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.EnsureCreatedAsync();
                }

                var scriptManager = provider.GetRequiredService<ScriptManager<DnsScript>>();
                scriptManager.FindAllPlugins();
                var graphManager = provider.GetRequiredService<GraphManager<DnsScript>>();

                var enterId = Guid.NewGuid();
                var arrayNodeId = Guid.NewGuid();
                var fallbackId = Guid.NewGuid();

                var request = new SavePipelineGraphRequest(
                    EnterId: enterId,
                    Nodes:
                    [
                        new SavePipelineNodeDto(
                            Id: enterId,
                            ScriptFullName: typeof(DnsEnter).FullName!,
                            GraphObject: new GraphObjectDto("Entry", 100, 120, "#10B981"),
                            Properties: null,
                            Links: new Dictionary<string, Guid?>(StringComparer.Ordinal)
                            {
                                ["Next"] = arrayNodeId,
                            }),
                        new SavePipelineNodeDto(
                            Id: arrayNodeId,
                            ScriptFullName: typeof(ArrayPropertyTestScript).FullName!,
                            GraphObject: new GraphObjectDto("Filter List", 420, 120, "#3B82F6"),
                            Properties: new Dictionary<string, JsonElement?>(StringComparer.Ordinal)
                            {
                                ["Domains"] = JsonSerializer.SerializeToElement(new[] { "ads.example", "track.example" }),
                                ["Ports"] = JsonSerializer.SerializeToElement(new[] { 53, 853 }),
                                ["Enabled"] = JsonSerializer.SerializeToElement(true),
                            },
                            Links: new Dictionary<string, Guid?>(StringComparer.Ordinal)
                            {
                                ["Next"] = fallbackId,
                            }),
                        new SavePipelineNodeDto(
                            Id: fallbackId,
                            ScriptFullName: typeof(DnsGraphNotConfigured).FullName!,
                            GraphObject: new GraphObjectDto(null, 740, 120, null),
                            Properties: new Dictionary<string, JsonElement?>(StringComparer.Ordinal)
                            {
                                ["Message"] = JsonSerializer.SerializeToElement("Blocked"),
                            },
                            Links: null),
                    ]);

                var graph = PipelineGraphMapper.FromSaveRequest("dns", null, request, scriptManager);
                await graphManager.SaveGraphAsync(graph);

                Assert.False(string.IsNullOrWhiteSpace(graph.Hash));

                var reloaded = await graphManager.LoadFromDb("dns");
                Assert.Equal(graph.Hash, reloaded.Hash);

                var dto = PipelineGraphMapper.ToGraphDto(reloaded);
                Assert.Equal(3, dto.Nodes.Count);

                var reloadedArrayDto = Assert.Single(dto.Nodes, n => n.Id == arrayNodeId);
                Assert.Equal("Filter List", reloadedArrayDto.GraphObject.VisibleName);
                Assert.Equal("#3B82F6", reloadedArrayDto.GraphObject.Color);
                Assert.Equal(420, reloadedArrayDto.GraphObject.X);

                var domainsProp = Assert.Single(reloadedArrayDto.Properties, p => p.Key == "Domains");
                Assert.Equal("array", domainsProp.Kind);
                Assert.Equal("string", domainsProp.ElementKind);

                var reloadedArrayScript = Assert.IsType<ArrayPropertyTestScript>(
                    Assert.IsType<DnsEnter>(reloaded.Enter).Next);
                Assert.Equal(["ads.example", "track.example"], reloadedArrayScript.Domains);
                Assert.Equal([53, 853], reloadedArrayScript.Ports);
                Assert.True(reloadedArrayScript.Enabled);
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
        public void FromSaveRequest_WithoutDnsEnter_Throws()
        {
            using var provider = CreateServiceProvider();
            var scriptManager = provider.GetRequiredService<ScriptManager<DnsScript>>();
            scriptManager.FindAllPlugins();

            var request = new SavePipelineGraphRequest(
                EnterId: null,
                Nodes:
                [
                    new SavePipelineNodeDto(
                        Id: Guid.NewGuid(),
                        ScriptFullName: typeof(DnsGraphNotConfigured).FullName!,
                        GraphObject: new GraphObjectDto(null, 0, 0, null),
                        Properties: null,
                        Links: null),
                ]);

            Assert.Throws<ArgumentException>(() =>
                PipelineGraphMapper.FromSaveRequest("dns", null, request, scriptManager));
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
    }

    internal sealed class ArrayPropertyTestScript : DnsScript
    {
        [Property(Name = "Domains", Description = "Blocked domains")]
        public string[] Domains { get; set; } = [];

        [Property(Name = "Ports", Description = "Ports list")]
        public List<int> Ports { get; set; } = [];

        [Property(Name = "Enabled")]
        public bool Enabled { get; set; }

        public override ValueTask Process(DnsContext dnsContext)
        {
            return ValueTask.CompletedTask;
        }
    }
}
