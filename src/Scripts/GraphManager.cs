using Mendako.Models;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Mendako.Scripts
{
    public class GraphManager<T>(IServiceProvider provider, ScriptManager<T> scriptManager, ILogger<GraphManager<T>> logger) where T : Script
    {
        public static string DefaultGraphName => typeof(T).IsAssignableFrom(typeof(DnsEnter)) ? "dns" : typeof(T).Name;

        private readonly ConcurrentDictionary<string, ScriptGraph<T>> _graphs = new(StringComparer.Ordinal);
        private ScriptGraph<T> _currentGraph = new(DefaultGraphName);

        public ScriptGraph<T> CurrentGraph => Volatile.Read(ref _currentGraph);

        public ScriptGraph<T>? GetGraph(string graphName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(graphName);
            return _graphs.TryGetValue(graphName, out var graph) ? graph : null;
        }

        public IReadOnlyCollection<ScriptGraph<T>> GetLoadedGraphs() => _graphs.Values.ToList();

        public Task<ScriptGraph<T>> LoadFromDb(CancellationToken cancellationToken = default)
        {
            return LoadFromDb(DefaultGraphName, cancellationToken);
        }

        public async Task<ScriptGraph<T>> LoadFromDb(string graphName, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(graphName);

            ScriptGraph<T> graph;
            var expectedScriptType = typeof(T).FullName ?? typeof(T).Name;

            var scope = provider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();

                var pipelineGraph = await db.PipelineGraphs
                    .AsNoTracking()
                    .Include(g => g.ScriptInstances)
                    .FirstOrDefaultAsync(g => g.Name == graphName, cancellationToken)
                    .ConfigureAwait(false);

                if (pipelineGraph is null)
                {
                    graph = await CreateInitialGraphAsync(db, graphName, expectedScriptType, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    ValidateScriptType(pipelineGraph, expectedScriptType);
                    graph = scriptManager.DeserializeGraph(pipelineGraph.ScriptInstances);
                    graph.Id = pipelineGraph.Id;
                    graph.Name = pipelineGraph.Name;
                    graph.Hash = ComputeGraphHash(graph);
                    logger.LogInformation(
                        "Loaded script graph '{GraphName}' [{GraphHash}] with {NodeCount} node(s) from database.",
                        graphName,
                        graph.Hash,
                        graph.Instances.Count);
                }
            }

            await PublishGraphAsync(graph).ConfigureAwait(false);
            return graph;
        }

        public async Task SaveGraphAsync(ScriptGraph<T> graph, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(graph);

            var graphName = string.IsNullOrWhiteSpace(graph.Name) ? DefaultGraphName : graph.Name;
            graph.Name = graphName;

            scriptManager.SerializeGraph(graph);
            graph.Hash = ComputeGraphHash(graph);

            var expectedScriptType = typeof(T).FullName ?? typeof(T).Name;

            var scope = provider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var now = DateTime.UtcNow;

                var pipelineGraph = await ResolveOrCreatePipelineGraphAsync(db, graph, graphName, expectedScriptType, now, cancellationToken)
                    .ConfigureAwait(false);

                graph.Id = pipelineGraph.Id;
                SyncGraphInstances(db, pipelineGraph, graph.Instances, now);

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            await PublishGraphAsync(graph).ConfigureAwait(false);
            logger.LogInformation(
                "Saved and published script graph '{GraphName}' [{GraphHash}] with {NodeCount} node(s).",
                graphName,
                graph.Hash,
                graph.Instances.Count);
        }

        public async Task<IReadOnlyList<PipelineGraphSummary>> GetAllGraphsAsync(CancellationToken cancellationToken = default)
        {
            var scope = provider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                return await db.PipelineGraphs
                    .AsNoTracking()
                    .OrderBy(g => g.Name)
                    .Select(g => new PipelineGraphSummary(
                        g.Id,
                        g.Name,
                        g.ScriptType,
                        g.ScriptInstances.Count,
                        g.UpdatedAtUtc))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private async Task<ScriptGraph<T>> CreateInitialGraphAsync(
            AppContext db,
            string graphName,
            string expectedScriptType,
            CancellationToken cancellationToken)
        {
            var pipelineGraph = new PipelineGraph
            {
                Name = graphName,
                ScriptType = expectedScriptType,
            };

            if (typeof(T).IsAssignableFrom(typeof(DnsEnter)))
            {
                var enter = scriptManager.GetScriptInstance(typeof(DnsEnter).FullName!);
                var fallback = scriptManager.GetScriptInstance(typeof(DnsGraphNotConfigured).FullName!);

                if (enter is DnsScript dnsEnter && fallback is DnsScript dnsFallback)
                {
                    dnsEnter.Next = dnsFallback;
                }

                var enterInstance = new ScriptInstance(enter)
                {
                    IsEnter = true,
                    PipelineGraphId = pipelineGraph.Id,
                    graphObject = new GraphObject
                    {
                        Position = new Position { X = 80, Y = 140 },
                    },
                };
                var fallbackInstance = new ScriptInstance(fallback)
                {
                    IsEnter = false,
                    PipelineGraphId = pipelineGraph.Id,
                    graphObject = new GraphObject
                    {
                        Position = new Position { X = 400, Y = 140 },
                    },
                };

                var defaultGraph = new ScriptGraph<T>(graphName, enter, [enterInstance, fallbackInstance], pipelineGraph.Id);
                scriptManager.SerializeGraph(defaultGraph);

                foreach (var instance in defaultGraph.Instances)
                {
                    instance.PipelineGraphId = pipelineGraph.Id;
                }

                db.PipelineGraphs.Add(pipelineGraph);
                db.ScriptInstances.AddRange(defaultGraph.Instances);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                defaultGraph.Hash = ComputeGraphHash(defaultGraph);
                logger.LogInformation(
                    "Initialized default DNS graph '{GraphName}' [{GraphHash}] with {NodeCount} node(s).",
                    graphName,
                    defaultGraph.Hash,
                    defaultGraph.Instances.Count);
                return defaultGraph;
            }

            db.PipelineGraphs.Add(pipelineGraph);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var emptyGraph = new ScriptGraph<T>(graphName, id: pipelineGraph.Id);
            emptyGraph.Hash = ComputeGraphHash(emptyGraph);
            logger.LogInformation("Initialized empty graph '{GraphName}' [{GraphHash}] for {ScriptType}.", graphName, emptyGraph.Hash, typeof(T).Name);
            return emptyGraph;
        }

        private static async Task<PipelineGraph> ResolveOrCreatePipelineGraphAsync(
            AppContext db,
            ScriptGraph<T> graph,
            string graphName,
            string expectedScriptType,
            DateTime now,
            CancellationToken cancellationToken)
        {
            var pipelineGraph = await db.PipelineGraphs
                .Include(g => g.ScriptInstances)
                .FirstOrDefaultAsync(g => g.Name == graphName, cancellationToken)
                .ConfigureAwait(false);

            if (pipelineGraph is null)
            {
                pipelineGraph = new PipelineGraph
                {
                    Id = graph.Id == Guid.Empty ? Guid.NewGuid() : graph.Id,
                    Name = graphName,
                    ScriptType = expectedScriptType,
                    UpdatedAtUtc = now,
                };
                db.PipelineGraphs.Add(pipelineGraph);
                return pipelineGraph;
            }

            ValidateScriptType(pipelineGraph, expectedScriptType);
            pipelineGraph.UpdatedAtUtc = now;
            return pipelineGraph;
        }

        private static void SyncGraphInstances(
            AppContext db,
            PipelineGraph pipelineGraph,
            IReadOnlyCollection<ScriptInstance> instances,
            DateTime now)
        {
            var existingById = pipelineGraph.ScriptInstances.ToDictionary(row => row.Id);
            var targetIds = instances.Select(instance => instance.Id).ToHashSet();

            db.ScriptInstances.RemoveRange(pipelineGraph.ScriptInstances.Where(row => !targetIds.Contains(row.Id)));

            foreach (var instance in instances)
            {
                instance.PipelineGraphId = pipelineGraph.Id;

                if (existingById.TryGetValue(instance.Id, out var existing))
                {
                    existing.PipelineGraphId = pipelineGraph.Id;
                    existing.FullName = instance.FullName;
                    existing.SerializedValues = instance.SerializedValues;
                    existing.IsEnter = instance.IsEnter;
                    existing.UpdatedAtUtc = now;
                    existing.IsDeleted = instance.IsDeleted;
                    existing.graphObject = CloneGraphObject(instance.graphObject);
                }
                else
                {
                    instance.UpdatedAtUtc = now;
                    db.ScriptInstances.Add(instance);
                }
            }
        }

        private static void ValidateScriptType(PipelineGraph pipelineGraph, string expectedScriptType)
        {
            if (!string.Equals(pipelineGraph.ScriptType, expectedScriptType, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Pipeline graph '{pipelineGraph.Name}' has script type '{pipelineGraph.ScriptType}', expected '{expectedScriptType}'.");
            }
        }

        private async Task PublishGraphAsync(ScriptGraph<T> graph)
        {
            await InitializeNodesAsync(graph).ConfigureAwait(false);
            _graphs[graph.Name] = graph;
            if (string.Equals(graph.Name, DefaultGraphName, StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _currentGraph, graph);
            }
        }

        private static async Task InitializeNodesAsync(ScriptGraph<T> graph)
        {
            foreach (var node in graph.GetAllNodes())
            {
                await node.Init().ConfigureAwait(false);
            }
        }

        private static GraphObject CloneGraphObject(GraphObject source)
        {
            return new GraphObject
            {
                VisibleName = source.VisibleName,
                Color = source.Color,
                Position = new Position
                {
                    X = source.Position.X,
                    Y = source.Position.Y,
                },
            };
        }

        public static string ComputeGraphHash(ScriptGraph<T> graph)
        {
            ArgumentNullException.ThrowIfNull(graph);

            var sb = new StringBuilder();
            sb.Append(graph.Name).Append('|').Append(graph.Enter?.Id).Append('\n');

            foreach (var instance in graph.Instances.OrderBy(i => i.Id))
            {
                sb.Append(instance.Id)
                    .Append('|').Append(instance.FullName)
                    .Append('|').Append(instance.IsEnter)
                    .Append('|').Append(instance.SerializedValues)
                    .Append('|').Append(instance.graphObject.VisibleName)
                    .Append('|').Append(instance.graphObject.Position.X.ToString(CultureInfo.InvariantCulture))
                    .Append(',').Append(instance.graphObject.Position.Y.ToString(CultureInfo.InvariantCulture))
                    .Append('|').Append(instance.graphObject.Color?.Value.ToString(CultureInfo.InvariantCulture) ?? "none")
                    .Append('\n');
            }

            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexStringLower(bytes)[..12];
        }
    }
}
