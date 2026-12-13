using Mendako.Scripts.Attributes;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using Mendako.Utils;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mendako.Scripts
{
    public class ScriptManager<T>(
        IServiceProvider provider,
        ILogger<ScriptManager<T>> logger,
        ScriptCompiler? scriptCompiler = null) where T : Interfaces.Script
    {
        private Dictionary<string, Type> _scripts = new Dictionary<string, Type>();

        private readonly static JsonSerializerOptions serializerOptions = new JsonSerializerOptions { WriteIndented = false};
        public void FindAllPlugins()
        {
            logger.LogInformation("Init plugin finding.");

            var assemblies = GetDiscoveryAssemblies();

            var newScriptDictionary = new Dictionary<string, Type>();

            var dnsScriptManagerType = typeof(T);
            foreach (var assembly in assemblies) {
                logger.LogDebug("Check {0} assembly..", assembly.FullName);

                var targetPlugins = assembly.GetTypes()
                    .Where(a => dnsScriptManagerType.IsAssignableFrom(a))
                    .Where(c=> !c.IsInterface && !c.IsAbstract)
                    .Where(b=>b.FullName is not null)
                    .ToArray();
                logger.LogDebug("Found {0} plugins..", targetPlugins.Length);

                foreach (var type in targetPlugins) {
                    newScriptDictionary[type.FullName!] = type;
                }
            }
            logger.LogInformation("Discovered {0} plugins, starting swap...", newScriptDictionary.Count);

            Interlocked.Exchange(ref _scripts, newScriptDictionary);


        }

        private IEnumerable<Assembly> GetDiscoveryAssemblies()
        {
            var baseAssemblies = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => scriptCompiler is null || AssemblyLoadContext.GetLoadContext(a)?.IsCollectible != true);

            return scriptCompiler is null
                ? baseAssemblies
                : baseAssemblies.Concat(scriptCompiler.GetLoadedAssemblies()).Distinct();
        }

        public T GetScriptInstance(string fullName) {
            if (_scripts.TryGetValue(fullName, out var type))
            {
                return ((T)ActivatorUtilities.CreateInstance(provider, type))!;

            }

            throw new PluginNotFoundException($"Excepted {fullName}");
        }

        public IEnumerable<string> GetScripts()
        {
            return _scripts.Keys.AsEnumerable();
        }

        public bool HasScript(string fullName) => _scripts.ContainsKey(fullName);
        public T DeserializeScript(string fullName, string value)
        {
            T instance = GetScriptInstance(fullName);
            DeserializeScript(instance, value);
            return instance;
        }
        public void DeserializeScript(T instance, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            if (JsonNode.Parse(value) is not JsonObject json)
            {
                return;
            }

            var type = instance.GetType();
            var properties = GetScriptProperties(type);

            foreach (var prop in properties.Where(p => p.CanWrite && !IsScriptLinkProperty(p)))
            {
                if (json.TryGetPropertyValue(prop.Name, out JsonNode? val))
                {
                    var parsed = val.Deserialize(prop.PropertyType, serializerOptions);
                    prop.SetValue(instance, parsed);
                }
            }
        }

        public string SerializeScript(T instance)
        {
            if (instance is MissingScriptPlaceholder missing)
            {
                return SerializeMissingPlaceholder(missing);
            }

            var type = instance.GetType();
            var properties = GetScriptProperties(type);

            JsonObject serialize = new JsonObject();

            foreach (var prop in properties)
            {
                var value = prop.GetValue(instance);

                JsonNode? node = IsScriptLinkProperty(prop)
                    ? JsonSerializer.SerializeToNode((value as Script)?.Id, typeof(Guid?), serializerOptions)
                    : JsonSerializer.SerializeToNode(value, prop.PropertyType, serializerOptions);

                serialize.Add(prop.Name, node);
            }

            return serialize.ToJsonString(serializerOptions);
        }

        private static string SerializeMissingPlaceholder(MissingScriptPlaceholder missing)
        {
            JsonObject obj;
            try
            {
                obj = string.IsNullOrWhiteSpace(missing.RawSerializedValues)
                    ? new JsonObject()
                    : (JsonNode.Parse(missing.RawSerializedValues) as JsonObject ?? new JsonObject());
            }
            catch (JsonException)
            {
                obj = new JsonObject();
            }

            obj["Next"] = JsonSerializer.SerializeToNode(missing.Next?.Id, typeof(Guid?), serializerOptions);
            return obj.ToJsonString(serializerOptions);
        }

        /// <summary>
        /// Serializes all reachable nodes from <see cref="ScriptGraph{T}.Enter"/> and any additional
        /// instances in <see cref="ScriptGraph{T}.Instances"/>, preserving existing instance metadata.
        /// </summary>
        public IReadOnlyList<ScriptInstance> SerializeGraph(ScriptGraph<T> graph)
        {
            ArgumentNullException.ThrowIfNull(graph);

            var existingById = new Dictionary<Guid, ScriptInstance>();
            foreach (var existing in graph.Instances)
            {
                var key = existing.Script?.Id ?? existing.Id;
                existingById.TryAdd(key, existing);
            }

            var visited = new HashSet<Guid>();
            var queue = new Queue<T>();
            var result = new List<ScriptInstance>();

            if (graph.Enter is not null && visited.Add(graph.Enter.Id))
            {
                queue.Enqueue(graph.Enter);
                DrainSerializationQueue(queue, visited, graph.Enter, graph.Id, existingById, result);
            }

            foreach (var existing in graph.Instances)
            {
                if (existing.Script is T extraScript)
                {
                    if (visited.Add(extraScript.Id))
                    {
                        queue.Enqueue(extraScript);
                        DrainSerializationQueue(queue, visited, graph.Enter, graph.Id, existingById, result);
                    }
                }
                else if (HasScript(existing.FullName) && visited.Add(existing.Id))
                {
                    existing.IsEnter = false;
                    if (graph.Id != Guid.Empty)
                    {
                        existing.PipelineGraphId = graph.Id;
                    }
                    result.Add(existing);
                }
            }

            graph.Instances = result;
            return result;
        }

        private void DrainSerializationQueue(
            Queue<T> queue,
            HashSet<Guid> visited,
            T? enter,
            Guid pipelineGraphId,
            Dictionary<Guid, ScriptInstance> existingById,
            List<ScriptInstance> result)
        {
            while (queue.Count > 0)
            {
                var script = queue.Dequeue();

                if (!existingById.TryGetValue(script.Id, out var instance))
                {
                    instance = new ScriptInstance(script);
                }

                instance.Id = script.Id;
                if (pipelineGraphId != Guid.Empty)
                {
                    instance.PipelineGraphId = pipelineGraphId;
                }
                instance.FullName = script is MissingScriptPlaceholder missing
                    ? missing.MissingFullName
                    : script.GetType().FullName!;
                instance.IsEnter = ReferenceEquals(script, enter);
                instance.Script = script;
                instance.SerializedValues = SerializeScript(script);

                result.Add(instance);

                foreach (var prop in GetScriptProperties(script.GetType()).Where(IsScriptLinkProperty))
                {
                    if (prop.GetValue(script) is T next && visited.Add(next.Id))
                    {
                        queue.Enqueue(next);
                    }
                }
            }
        }

        /// <summary>
        /// Deserializes a collection of <see cref="ScriptInstance"/> records into a <see cref="ScriptGraph{T}"/>
        /// and resolves all script-typed property links across the graph.
        /// </summary>
        public ScriptGraph<T> DeserializeGraph(IEnumerable<ScriptInstance> instances)
        {
            ArgumentNullException.ThrowIfNull(instances);

            var instanceList = new List<ScriptInstance>();
            var nodesById = new Dictionary<Guid, T>();
            var seenIds = new HashSet<Guid>();
            T? enter = null;

            foreach (var instance in instances)
            {
                if (!seenIds.Add(instance.Id))
                {
                    continue;
                }

                var script = TryCreateScriptForInstance(instance);
                if (script is null)
                {
                    continue;
                }

                script.Id = instance.Id;
                instance.Script = script;

                nodesById[instance.Id] = script;
                instanceList.Add(instance);

                if (instance.IsEnter && enter is null)
                {
                    enter = script;
                }
            }

            foreach (var instance in instanceList)
            {
                if (instance.Script is T script)
                {
                    ResolveLinks(instance, script, nodesById);
                }
            }

            return new ScriptGraph<T>(enter, instanceList);
        }

        private T? TryCreateScriptForInstance(ScriptInstance instance)
        {
            if (HasScript(instance.FullName))
            {
                return DeserializeScript(instance.FullName, instance.SerializedValues);
            }

            if (IsOtherScriptDomain(instance.FullName))
            {
                logger.LogDebug("Skipping script instance {ScriptId} with non-matching domain type {FullName}.", instance.Id, instance.FullName);
                return null;
            }

            if (typeof(T).IsAssignableFrom(typeof(DnsScript)))
            {
                logger.LogWarning("Creating placeholder node for missing script {FullName} ({ScriptId}).", instance.FullName, instance.Id);
                return (T)(Script)new MissingScriptPlaceholder
                {
                    Id = instance.Id,
                    MissingFullName = instance.FullName,
                    RawSerializedValues = instance.SerializedValues,
                };
            }

            logger.LogDebug("Skipping script instance {ScriptId} with unregistered type {FullName}.", instance.Id, instance.FullName);
            return null;
        }

        internal static IEnumerable<PropertyInfo> GetScriptProperties(Type type)
        {
            return type
                .GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(property => property.GetCustomAttribute<PropertyAttribute>() is not null);
        }

        internal static bool IsScriptLinkProperty(PropertyInfo property)
        {
            return typeof(Script).IsAssignableFrom(property.PropertyType);
        }

        private bool IsOtherScriptDomain(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName))
            {
                return false;
            }

            foreach (var assembly in GetDiscoveryAssemblies())
            {
                var candidate = assembly.GetType(fullName, throwOnError: false, ignoreCase: false);
                if (candidate is not null
                    && typeof(Script).IsAssignableFrom(candidate)
                    && !typeof(T).IsAssignableFrom(candidate))
                {
                    return true;
                }
            }

            return false;
        }

        private static void ResolveLinks(ScriptInstance instance, T script, Dictionary<Guid, T> nodesById)
        {
            if (string.IsNullOrWhiteSpace(instance.SerializedValues))
            {
                return;
            }

            if (JsonNode.Parse(instance.SerializedValues) is not JsonObject json)
            {
                return;
            }

            foreach (var prop in GetScriptProperties(script.GetType()).Where(p => p.CanWrite && IsScriptLinkProperty(p)))
            {
                if (!json.TryGetPropertyValue(prop.Name, out JsonNode? val) || val is null)
                {
                    prop.SetValue(script, null);
                    continue;
                }

                var targetId = val.Deserialize<Guid?>(serializerOptions);
                if (targetId is Guid id && nodesById.TryGetValue(id, out var targetNode) && prop.PropertyType.IsInstanceOfType(targetNode))
                {
                    prop.SetValue(script, targetNode);
                }
                else
                {
                    prop.SetValue(script, null);
                }
            }
        }
    }
}
