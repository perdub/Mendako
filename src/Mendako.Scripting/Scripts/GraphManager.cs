using Mendako.Models;
using Mendako.Scripts.Interfaces;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mendako.Scripts
{
    public class GraphManager<T>(IServiceProvider provider, ScriptManager<T> scriptManager, ILogger<GraphManager<T>> logger) where T : Script
    {
        public static string DefaultGraphName =>
            string.Equals(typeof(T).FullName, "Mendako.Scripts.Interfaces.DnsScript", StringComparison.Ordinal)
            || typeof(T) == typeof(Script)
                ? "dns"
                : typeof(T).Name;

        public const string SettingVersionRetentionDays = "pipeline_version_retention_days";
        public const string SettingVersionMaxCount = "pipeline_version_max_count";
        public const string SettingLiveVersionDebounceSeconds = "pipeline_live_version_debounce_seconds";

        private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

        private readonly ConcurrentDictionary<string, ScriptGraph<T>> _graphs = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _liveVersionTimers = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _liveVersionLastNotes = new(StringComparer.Ordinal);
        private ScriptGraph<T> _currentGraph = new(DefaultGraphName);

        public static async Task<int> BackfillCompressedSnapshotsAsync(
            AppContext db,
            CancellationToken cancellationToken = default)
        {
            var legacyVersions = await db.PipelineGraphVersions
                .Where(v => v.SnapshotCompressed.Length == 0 && v.SnapshotJson != "")
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (legacyVersions.Count == 0)
            {
                return 0;
            }

            foreach (var version in legacyVersions)
            {
                version.SnapshotCompressed = CompressUtf8(version.SnapshotJson);
                version.SnapshotJson = string.Empty;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return legacyVersions.Count;
        }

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

        public Task SaveGraphAsync(ScriptGraph<T> graph, CancellationToken cancellationToken = default)
        {
            return SaveGraphAsync(graph, versionNote: null, switchToExistingVersionId: null, cancellationToken);
        }

        public async Task SaveGraphAsync(
            ScriptGraph<T> graph,
            string? versionNote,
            Guid? switchToExistingVersionId = null,
            CancellationToken cancellationToken = default)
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
                ApplyGraphVersionUpdate(db, pipelineGraph, graph, versionNote, switchToExistingVersionId, now);

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            await PublishGraphAsync(graph).ConfigureAwait(false);
            logger.LogInformation(
                "Saved and published script graph '{GraphName}' [{GraphHash}] with {NodeCount} node(s).",
                graphName,
                graph.Hash,
                graph.Instances.Count);
        }

        public async Task SaveDraftAsync(string graphName, string draftJson, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(graphName);
            ArgumentException.ThrowIfNullOrWhiteSpace(draftJson);

            var scope = provider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var pipelineGraph = await db.PipelineGraphs
                    .FirstOrDefaultAsync(g => g.Name == graphName, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Pipeline graph '{graphName}' was not found.");

                pipelineGraph.DraftJson = draftJson;
                pipelineGraph.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task ClearDraftAsync(string graphName, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(graphName);

            var scope = provider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var pipelineGraph = await db.PipelineGraphs
                    .FirstOrDefaultAsync(g => g.Name == graphName, cancellationToken)
                    .ConfigureAwait(false);

                if (pipelineGraph is not null && pipelineGraph.DraftJson is not null)
                {
                    pipelineGraph.DraftJson = null;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }

        public async Task<(Guid? ActiveVersionId, string? DraftJson, IReadOnlyList<(PipelineGraphVersion Version, ScriptGraph<T> Snapshot)> Versions)>
            GetVersionsAsync(string graphName, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(graphName);

            var scope = provider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var pipelineGraph = await db.PipelineGraphs
                    .AsNoTracking()
                    .Include(g => g.Versions)
                    .FirstOrDefaultAsync(g => g.Name == graphName, cancellationToken)
                    .ConfigureAwait(false);

                if (pipelineGraph is null)
                {
                    return (null, null, []);
                }

                var items = pipelineGraph.Versions
                    .OrderByDescending(v => v.VersionNumber)
                    .Select(v => (v, DeserializeVersionSnapshot(pipelineGraph.Id, graphName, ReadVersionSnapshotJson(v), v.GraphHash)))
                    .ToList();

                return (pipelineGraph.ActiveVersionId, pipelineGraph.DraftJson, items);
            }
        }

        public async Task<ScriptGraph<T>> RollbackToVersionAsync(
            string graphName,
            Guid versionId,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(graphName);

            ScriptGraph<T> restored;
            var scope = provider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var pipelineGraph = await db.PipelineGraphs
                    .AsNoTracking()
                    .Include(g => g.Versions)
                    .FirstOrDefaultAsync(g => g.Name == graphName, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Pipeline graph '{graphName}' was not found.");

                var targetVersion = pipelineGraph.Versions.FirstOrDefault(v => v.Id == versionId)
                    ?? throw new KeyNotFoundException($"Graph version '{versionId}' was not found.");

                restored = DeserializeVersionSnapshot(
                    pipelineGraph.Id,
                    graphName,
                    ReadVersionSnapshotJson(targetVersion),
                    targetVersion.GraphHash);
            }

            await SaveGraphAsync(restored, versionNote: null, switchToExistingVersionId: versionId, cancellationToken)
                .ConfigureAwait(false);
            return restored;
        }

        public async Task<ScriptGraph<T>> InvokeNodeActionAsync(
            string graphName,
            Guid nodeId,
            string actionName,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(graphName);
            ArgumentException.ThrowIfNullOrWhiteSpace(actionName);

            var graph = GetGraph(graphName);
            if (graph is null && string.Equals(graphName, DefaultGraphName, StringComparison.Ordinal))
            {
                graph = CurrentGraph;
            }

            if (graph is null)
            {
                throw new KeyNotFoundException($"Pipeline graph '{graphName}' is not loaded.");
            }

            var instance = graph.Instances.FirstOrDefault(i => i.Script?.Id == nodeId)
                ?? throw new KeyNotFoundException($"Node '{nodeId}' was not found in live graph '{graphName}'.");

            var script = instance.Script!;
            var method = script.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m =>
                    string.Equals(m.Name, actionName, StringComparison.OrdinalIgnoreCase)
                    && m.GetCustomAttribute<Mendako.Scripts.Attributes.NodeActionAttribute>() is not null);

            if (method is null)
            {
                throw new ArgumentException($"Action '{actionName}' was not found on '{script.GetType().Name}'.", nameof(actionName));
            }

            var parameters = method.GetParameters();
            object? result;
            if (parameters.Length == 0)
            {
                result = method.Invoke(script, null);
            }
            else if (parameters.Length == 1 && parameters[0].ParameterType == typeof(CancellationToken))
            {
                result = method.Invoke(script, [cancellationToken]);
            }
            else
            {
                throw new ArgumentException($"Action '{actionName}' has unsupported parameters.", nameof(actionName));
            }

            if (result is Task task)
            {
                await task.ConfigureAwait(false);
            }
            else if (result is ValueTask valueTask)
            {
                await valueTask.ConfigureAwait(false);
            }

            return graph;
        }

        public async Task<ScriptGraph<T>> SetLivePropertyAsync(
            string graphName,
            Guid nodeId,
            string propertyName,
            string rawValue,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(graphName);
            ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
            ArgumentNullException.ThrowIfNull(rawValue);

            var graph = GetGraph(graphName);
            if (graph is null && string.Equals(graphName, DefaultGraphName, StringComparison.Ordinal))
            {
                graph = CurrentGraph;
            }

            if (graph is null)
            {
                throw new KeyNotFoundException($"Pipeline graph '{graphName}' is not loaded.");
            }

            var instance = graph.Instances.FirstOrDefault(i => i.Script?.Id == nodeId)
                ?? throw new KeyNotFoundException($"Node '{nodeId}' was not found in live graph '{graphName}'.");

            var script = instance.Script!;
            var prop = script.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public);
            if (prop is null || !prop.CanWrite)
            {
                throw new ArgumentException($"Writable property '{propertyName}' was not found on '{script.GetType().Name}'.", nameof(propertyName));
            }

            var attr = prop.GetCustomAttribute<Mendako.Scripts.Attributes.PropertyAttribute>();
            if (attr is null || attr.ReadOnly)
            {
                throw new ArgumentException($"Property '{propertyName}' on '{script.GetType().Name}' is not an editable [Property].", nameof(propertyName));
            }

            object parsed;
            var underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            if (underlying.IsEnum)
            {
                if (!Enum.TryParse(underlying, rawValue.Trim(), ignoreCase: true, out var parsedEnum)
                    || !Enum.IsDefined(underlying, parsedEnum))
                {
                    throw new ArgumentException($"Invalid value '{rawValue}' for enum '{propertyName}'.", nameof(rawValue));
                }
                parsed = parsedEnum;
            }
            else if (underlying == typeof(bool))
            {
                if (!bool.TryParse(rawValue.Trim(), out var parsedBool))
                {
                    throw new ArgumentException($"Invalid value '{rawValue}' for boolean '{propertyName}'.", nameof(rawValue));
                }
                parsed = parsedBool;
            }
            else
            {
                throw new ArgumentException($"Live updates currently support enum and boolean properties (got '{underlying.Name}').", nameof(propertyName));
            }

            prop.SetValue(script, parsed);
            scriptManager.SerializeGraph(graph);
            graph.Hash = ComputeGraphHash(graph);

            var scope = provider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var now = DateTime.UtcNow;

                var dbRow = await db.ScriptInstances
                    .FirstOrDefaultAsync(r => r.Id == nodeId, cancellationToken)
                    .ConfigureAwait(false);
                if (dbRow is not null)
                {
                    dbRow.SerializedValues = instance.SerializedValues;
                    dbRow.UpdatedAtUtc = now;
                }

                var pipelineGraph = await db.PipelineGraphs
                    .FirstOrDefaultAsync(g => g.Id == graph.Id || g.Name == graphName, cancellationToken)
                    .ConfigureAwait(false);
                if (pipelineGraph is not null)
                {
                    pipelineGraph.UpdatedAtUtc = now;
                    if (pipelineGraph.ActiveVersionId.HasValue)
                    {
                        var activeVer = await db.PipelineGraphVersions
                            .FirstOrDefaultAsync(v => v.Id == pipelineGraph.ActiveVersionId.Value, cancellationToken)
                            .ConfigureAwait(false);
                        if (activeVer is not null)
                        {
                            activeVer.GraphHash = graph.Hash;
                            activeVer.SnapshotCompressed = CompressSnapshot(graph);
                            activeVer.SnapshotJson = string.Empty;
                        }
                    }
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            ScheduleDebouncedLiveVersion(graphName, $"Live: {script.GetType().Name}.{propertyName} = {rawValue}");

            logger.LogInformation(
                "Live-updated {NodeId}.{Property} = '{Value}' in graph '{GraphName}' [{GraphHash}].",
                nodeId,
                propertyName,
                rawValue,
                graphName,
                graph.Hash);
            return graph;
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

            if (scriptManager.HasScript("Mendako.Scripts.Default.Dns.DnsEnter"))
            {
                var enter = scriptManager.GetScriptInstance("Mendako.Scripts.Default.Dns.DnsEnter");
                var antiAmp = scriptManager.GetScriptInstance("Mendako.Scripts.Default.Dns.QualityOfLifeScripts");
                var authoritative = scriptManager.GetScriptInstance("Mendako.Scripts.Default.Dns.DnsAuthoritativeServer");
                var cache = scriptManager.GetScriptInstance("Mendako.Scripts.Default.Dns.DnsCacheNode");
                var upstream = scriptManager.GetScriptInstance("Mendako.Scripts.Default.Dns.DnsMultiUpstream");

                if (enter is IPipelineEntryScript)
                {
                    SetNodeProperty(upstream, "Upstreams", new[]
                    {
                        "tls://1.1.1.1",
                        "tls://8.8.8.8",
                        "https://cloudflare-dns.com/dns-query",
                        "https://dns.google/dns-query",
                    });
                    SetEnumProperty(upstream, "Strategy", "RoundRobin");

                    SetNodeProperty(enter, "Next", antiAmp);
                    SetNodeProperty(antiAmp, "Next", authoritative);
                    SetNodeProperty(authoritative, "Fallback", cache);
                    SetNodeProperty(cache, "Next", upstream);
                }

                ScriptInstance MakeInstance(T node, bool isEnter, int x, int y) => new(node)
                {
                    IsEnter = isEnter,
                    PipelineGraphId = pipelineGraph.Id,
                    graphObject = new GraphObject
                    {
                        Position = new Position { X = x, Y = y },
                    },
                };

                var instances = new List<ScriptInstance>
                {
                    MakeInstance(enter, true, 60, 160),
                    MakeInstance(antiAmp, false, 320, 160),
                    MakeInstance(authoritative, false, 600, 160),
                    MakeInstance(cache, false, 880, 160),
                    MakeInstance(upstream, false, 1160, 160),
                };

                var defaultGraph = new ScriptGraph<T>(graphName, enter, instances, pipelineGraph.Id);
                scriptManager.SerializeGraph(defaultGraph);

                foreach (var instance in defaultGraph.Instances)
                {
                    instance.PipelineGraphId = pipelineGraph.Id;
                }

                db.PipelineGraphs.Add(pipelineGraph);
                db.ScriptInstances.AddRange(defaultGraph.Instances);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                defaultGraph.Hash = ComputeGraphHash(defaultGraph);
                ApplyGraphVersionUpdate(db, pipelineGraph, defaultGraph, "Initial default graph", null, DateTime.UtcNow);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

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
                .Include(g => g.Versions)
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
            graph.AttachNodes();
            await InitializeNodesAsync(graph).ConfigureAwait(false);
            var previousGraph = _graphs.TryGetValue(graph.Name, out var existingGraph) ? existingGraph : null;
            _graphs[graph.Name] = graph;
            if (string.Equals(graph.Name, DefaultGraphName, StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _currentGraph, graph);
            }

            if (previousGraph is not null && !ReferenceEquals(previousGraph, graph))
            {
                DisposeGraphNodes(previousGraph);
            }
        }

        private void DisposeGraphNodes(ScriptGraph<T> graph)
        {
            foreach (var node in graph.GetAllNodes())
            {
                try
                {
                    node.Dispose();
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Error disposing replaced script node {NodeId}.", node.Id);
                }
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
                Description = source.Description,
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
                    .Append('|').Append(instance.graphObject.Description)
                    .Append('|').Append(instance.graphObject.Position.X.ToString(CultureInfo.InvariantCulture))
                    .Append(',').Append(instance.graphObject.Position.Y.ToString(CultureInfo.InvariantCulture))
                    .Append('|').Append(instance.graphObject.Color?.Value.ToString(CultureInfo.InvariantCulture) ?? "none")
                    .Append('\n');
            }

            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexStringLower(bytes)[..12];
        }

        private static void ApplyGraphVersionUpdate(
            AppContext db,
            PipelineGraph pipelineGraph,
            ScriptGraph<T> graph,
            string? versionNote,
            Guid? switchToExistingVersionId,
            DateTime now)
        {
            pipelineGraph.DraftJson = null;

            if (switchToExistingVersionId.HasValue)
            {
                pipelineGraph.ActiveVersionId = switchToExistingVersionId.Value;
                return;
            }

            var nextNumber = pipelineGraph.Versions.Count == 0
                ? 1
                : pipelineGraph.Versions.Max(v => v.VersionNumber) + 1;

            var version = new PipelineGraphVersion
            {
                PipelineGraphId = pipelineGraph.Id,
                VersionNumber = nextNumber,
                GraphHash = graph.Hash,
                SnapshotJson = string.Empty,
                SnapshotCompressed = CompressSnapshot(graph),
                Note = string.IsNullOrWhiteSpace(versionNote) ? null : versionNote.Trim(),
                CreatedAtUtc = now,
            };

            pipelineGraph.Versions.Add(version);
            db.PipelineGraphVersions.Add(version);
            pipelineGraph.ActiveVersionId = version.Id;

            PruneOldVersions(db, pipelineGraph, now);
        }

        private void ScheduleDebouncedLiveVersion(string graphName, string note)
        {
            _liveVersionLastNotes[graphName] = note;
            var nextCts = new CancellationTokenSource();
            if (_liveVersionTimers.TryGetValue(graphName, out var prevCts))
            {
                try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
                prevCts.Dispose();
            }
            _liveVersionTimers[graphName] = nextCts;

            _ = Task.Run(async () =>
            {
                try
                {
                    var debounceSeconds = await ReadIntSettingAsync(SettingLiveVersionDebounceSeconds, defaultValue: 30, min: 0, max: 3600, nextCts.Token)
                        .ConfigureAwait(false);
                    if (debounceSeconds <= 0)
                    {
                        return;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(debounceSeconds), nextCts.Token).ConfigureAwait(false);
                    var liveGraph = GetGraph(graphName);
                    if (liveGraph is null)
                    {
                        return;
                    }

                    await using var scope = provider.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    var pipelineGraph = await db.PipelineGraphs
                        .Include(g => g.Versions)
                        .FirstOrDefaultAsync(g => g.Id == liveGraph.Id || g.Name == graphName, nextCts.Token)
                        .ConfigureAwait(false);
                    if (pipelineGraph is null)
                    {
                        return;
                    }

                    var finalNote = _liveVersionLastNotes.TryGetValue(graphName, out var latestNote) ? latestNote : note;
                    ApplyGraphVersionUpdate(db, pipelineGraph, liveGraph, finalNote, switchToExistingVersionId: null, DateTime.UtcNow);
                    await db.SaveChangesAsync(nextCts.Token).ConfigureAwait(false);
                    logger.LogDebug("Committed debounced live graph version for '{GraphName}'.", graphName);
                }
                catch (OperationCanceledException)
                {
                    // Coalesced by a newer live edit
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed to record debounced live version for graph '{GraphName}'.", graphName);
                }
            });
        }

        private async Task<int> ReadIntSettingAsync(string key, int defaultValue, int min, int max, CancellationToken ct)
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppContext>();
            var row = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct).ConfigureAwait(false);
            if (row is not null && int.TryParse(row.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return Math.Clamp(parsed, min, max);
            }

            return defaultValue;
        }

        private static void PruneOldVersions(AppContext db, PipelineGraph pipelineGraph, DateTime nowUtc)
        {
            var retentionDays = 30;
            var maxCount = 50;

            var settings = db.Settings.AsNoTracking()
                .Where(s => s.Key == SettingVersionRetentionDays || s.Key == SettingVersionMaxCount)
                .ToList();
            foreach (var s in settings)
            {
                if (string.Equals(s.Key, SettingVersionRetentionDays, StringComparison.Ordinal)
                    && int.TryParse(s.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days)
                    && days >= 0)
                {
                    retentionDays = days;
                }
                else if (string.Equals(s.Key, SettingVersionMaxCount, StringComparison.Ordinal)
                    && int.TryParse(s.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cap)
                    && cap >= 0)
                {
                    maxCount = cap;
                }
            }

            var ordered = pipelineGraph.Versions
                .OrderByDescending(v => v.VersionNumber)
                .ToList();

            var cutoff = retentionDays > 0 ? nowUtc.AddDays(-retentionDays) : (DateTime?)null;
            var toRemove = new List<PipelineGraphVersion>();

            for (var i = 0; i < ordered.Count; i++)
            {
                var v = ordered[i];
                if (pipelineGraph.ActiveVersionId.HasValue && v.Id == pipelineGraph.ActiveVersionId.Value)
                {
                    continue;
                }

                var exceedsCount = maxCount > 0 && i >= maxCount;
                var exceedsAge = cutoff.HasValue && v.CreatedAtUtc < cutoff.Value;
                if (exceedsCount || exceedsAge)
                {
                    toRemove.Add(v);
                }
            }

            if (toRemove.Count > 0)
            {
                foreach (var old in toRemove)
                {
                    pipelineGraph.Versions.Remove(old);
                    db.PipelineGraphVersions.Remove(old);
                }
            }
        }

        private static byte[] CompressSnapshot(ScriptGraph<T> graph)
        {
            return CompressUtf8(SerializeSnapshot(graph));
        }

        private static string ReadVersionSnapshotJson(PipelineGraphVersion version)
        {
            if (version.SnapshotCompressed is { Length: > 0 })
            {
                return DecompressUtf8(version.SnapshotCompressed);
            }

            return version.SnapshotJson;
        }

        private static byte[] CompressUtf8(string text)
        {
            var rawBytes = Encoding.UTF8.GetBytes(text);
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                gzip.Write(rawBytes);
            }

            return output.ToArray();
        }

        private static string DecompressUtf8(byte[] compressed)
        {
            using var input = new MemoryStream(compressed);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        private static string SerializeSnapshot(ScriptGraph<T> graph)
        {
            var nodes = graph.Instances.Select(i => new GraphVersionNodeSnapshot(
                i.Id,
                i.FullName,
                i.IsEnter,
                i.SerializedValues,
                new GraphObjectSnapshot(
                    i.graphObject.VisibleName,
                    i.graphObject.Position.X,
                    i.graphObject.Position.Y,
                    i.graphObject.Color?.Value,
                    i.graphObject.Description))).ToList();

            var snapshot = new GraphVersionSnapshot(graph.Enter?.Id, nodes);
            return JsonSerializer.Serialize(snapshot, SnapshotJsonOptions);
        }

        private ScriptGraph<T> DeserializeVersionSnapshot(
            Guid graphId,
            string graphName,
            string snapshotJson,
            string graphHash)
        {
            var snapshot = JsonSerializer.Deserialize<GraphVersionSnapshot>(snapshotJson, SnapshotJsonOptions)
                ?? throw new InvalidOperationException("Corrupted pipeline version snapshot.");

            var instances = snapshot.Nodes.Select(n => new ScriptInstance
            {
                Id = n.Id,
                PipelineGraphId = graphId,
                FullName = n.FullName,
                IsEnter = n.IsEnter,
                SerializedValues = n.SerializedValues,
                graphObject = new GraphObject
                {
                    VisibleName = n.GraphObject.VisibleName,
                    Description = n.GraphObject.Description,
                    Color = n.GraphObject.Color.HasValue ? new NodeColor(n.GraphObject.Color.Value) : null,
                    Position = new Position { X = n.GraphObject.X, Y = n.GraphObject.Y },
                },
            }).ToList();

            var graph = scriptManager.DeserializeGraph(instances);
            graph.Id = graphId;
            graph.Name = graphName;
            graph.Hash = graphHash;
            return graph;
        }

        private static void SetNodeProperty(object target, string propertyName, object? value)
        {
            var property = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public);
            if (property?.CanWrite == true)
            {
                property.SetValue(target, value);
            }
        }

        private static void SetEnumProperty(object target, string propertyName, string enumValueName)
        {
            var property = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public);
            if (property?.CanWrite == true && property.PropertyType.IsEnum)
            {
                property.SetValue(target, Enum.Parse(property.PropertyType, enumValueName, ignoreCase: false));
            }
        }

        private sealed record GraphVersionSnapshot(Guid? EnterId, IReadOnlyList<GraphVersionNodeSnapshot> Nodes);

        private sealed record GraphVersionNodeSnapshot(
            Guid Id,
            string FullName,
            bool IsEnter,
            string SerializedValues,
            GraphObjectSnapshot GraphObject);

        private sealed record GraphObjectSnapshot(string? VisibleName, int X, int Y, uint? Color, string? Description = null);
    }
}
