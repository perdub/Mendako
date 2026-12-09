using Mendako.Models;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Scripts
{
    public class GraphManager<T>(IServiceProvider provider, ScriptManager<T> scriptManager, ILogger<GraphManager<T>> logger) where T : Script
    {
        private ScriptGraph<T> _currentGraph = new ScriptGraph<T>();

        public ScriptGraph<T> CurrentGraph => Volatile.Read(ref _currentGraph);

        public async Task LoadFromDb(CancellationToken cancellationToken = default)
        {
            ScriptGraph<T> graph;

            var scope = provider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();

                var knownScripts = scriptManager.GetScripts().ToList();

                var instances = await db.ScriptInstances
                    .AsNoTracking()
                    .Where(instance => knownScripts.Contains(instance.FullName))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (instances.Count == 0)
                {
                    if (typeof(T).IsAssignableFrom(typeof(DnsEnter)))
                    {
                        var enter = scriptManager.GetScriptInstance(typeof(DnsEnter).FullName!);
                        var enterInstance = new ScriptInstance(enter) { IsEnter = true };
                        var defaultGraph = new ScriptGraph<T>(enter, [enterInstance]);
                        scriptManager.SerializeGraph(defaultGraph);

                        db.ScriptInstances.AddRange(defaultGraph.Instances);
                        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                        graph = defaultGraph;
                        logger.LogInformation("Initialized default DNS graph with {NodeCount} node(s).", graph.Instances.Count);
                    }
                    else
                    {
                        graph = new ScriptGraph<T>();
                        logger.LogInformation("No script instances found in database; initialized empty graph for {ScriptType}.", typeof(T).Name);
                    }
                }
                else
                {
                    graph = scriptManager.DeserializeGraph(instances);
                    logger.LogInformation("Loaded script graph with {NodeCount} node(s) from database.", graph.Instances.Count);
                }
            }

            await InitializeNodesAsync(graph).ConfigureAwait(false);
            Interlocked.Exchange(ref _currentGraph, graph);
        }

        public async Task SaveGraphAsync(ScriptGraph<T> graph, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(graph);

            scriptManager.SerializeGraph(graph);

            var scope = provider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();

                var knownScripts = scriptManager.GetScripts().ToList();

                var existingRows = await db.ScriptInstances
                    .Where(instance => knownScripts.Contains(instance.FullName))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var existingById = existingRows.ToDictionary(row => row.Id);
                var targetIds = graph.Instances.Select(instance => instance.Id).ToHashSet();

                db.ScriptInstances.RemoveRange(existingRows.Where(row => !targetIds.Contains(row.Id)));

                var now = DateTime.UtcNow;
                foreach (var instance in graph.Instances)
                {
                    if (existingById.TryGetValue(instance.Id, out var existing))
                    {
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

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            await InitializeNodesAsync(graph).ConfigureAwait(false);
            Interlocked.Exchange(ref _currentGraph, graph);

            logger.LogInformation("Saved and published script graph with {NodeCount} node(s).", graph.Instances.Count);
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
                Position = new Position
                {
                    X = source.Position.X,
                    Y = source.Position.Y,
                },
            };
        }
    }
}
