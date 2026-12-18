using Mendako.DTOs;
using Mendako.Models;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mendako.Scripts
{
    public static class PipelineGraphMapper
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            Converters = { new JsonStringEnumConverter() },
        };

        public static PipelineGraphDetailsDto ToGraphDto(
            ScriptGraph<DnsScript> graph,
            Func<string, IReadOnlyList<string>?>? optionResolver = null)
        {
            ArgumentNullException.ThrowIfNull(graph);

            var nodes = new List<PipelineNodeDto>();
            var seenIds = new HashSet<Guid>();

            foreach (var instance in graph.Instances)
            {
                if (instance.Script is not DnsScript node || !seenIds.Add(node.Id))
                {
                    continue;
                }

                nodes.Add(ToNodeDto(instance, node, ReferenceEquals(node, graph.Enter), optionResolver));
            }

            return new PipelineGraphDetailsDto(
                Id: graph.Id,
                Name: graph.Name,
                ScriptType: typeof(DnsScript).FullName ?? nameof(DnsScript),
                Hash: graph.Hash,
                EnterId: graph.Enter?.Id,
                Nodes: nodes);
        }

        public static IReadOnlyList<ScriptDescriptorDto> GetCatalog(
            ScriptManager<DnsScript> scriptManager,
            Func<string, IReadOnlyList<string>?>? optionResolver = null)
        {
            ArgumentNullException.ThrowIfNull(scriptManager);

            var result = new List<ScriptDescriptorDto>();

            var missingTypeName = typeof(MissingScriptPlaceholder).FullName;
            foreach (var fullName in scriptManager.GetScripts()
                .Where(s => !string.Equals(s, missingTypeName, StringComparison.Ordinal))
                .OrderBy(s => s, StringComparer.Ordinal))
            {
                using var instance = scriptManager.GetScriptInstance(fullName);
                var (properties, links) = ExtractNodeMembers(instance, optionResolver);
                var shortName = fullName.Split('.').LastOrDefault() ?? fullName;
                var nodeAttr = instance.GetType().GetCustomAttribute<ScriptNodeAttribute>(inherit: false);

                result.Add(new ScriptDescriptorDto(
                    FullName: fullName,
                    ShortName: shortName,
                    Properties: properties,
                    Links: links,
                    DisplayName: nodeAttr?.Name,
                    Category: nodeAttr?.Category,
                    Description: nodeAttr?.Description));
            }

            return result;
        }

        public static ScriptGraph<DnsScript> FromSaveRequest(
            string graphName,
            Guid? existingGraphId,
            SavePipelineGraphRequest request,
            ScriptManager<DnsScript> scriptManager)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(graphName);
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(scriptManager);

            if (request.Nodes is null || request.Nodes.Count == 0)
            {
                throw new ArgumentException("Pipeline graph must contain at least one node.");
            }

            var scriptsById = new Dictionary<Guid, DnsScript>();
            var nodesById = new Dictionary<Guid, SavePipelineNodeDto>();
            var instances = new List<ScriptInstance>();
            DnsScript? enter = null;

            foreach (var nodeDto in request.Nodes)
            {
                if (nodeDto.Id == Guid.Empty)
                {
                    throw new ArgumentException("Node ID cannot be empty.");
                }

                if (!nodesById.TryAdd(nodeDto.Id, nodeDto))
                {
                    throw new ArgumentException($"Duplicate node ID '{nodeDto.Id}'.");
                }

                DnsScript script;
                if (scriptManager.HasScript(nodeDto.ScriptFullName)
                    && !string.Equals(nodeDto.ScriptFullName, typeof(MissingScriptPlaceholder).FullName, StringComparison.Ordinal))
                {
                    script = scriptManager.GetScriptInstance(nodeDto.ScriptFullName);
                    script.Id = nodeDto.Id;
                    ApplyScalarProperties(script, nodeDto.Properties);
                }
                else
                {
                    script = new MissingScriptPlaceholder
                    {
                        Id = nodeDto.Id,
                        MissingFullName = nodeDto.ScriptFullName,
                        RawSerializedValues = BuildMissingRawJson(nodeDto),
                    };
                }

                if (script is IPipelineEntryScript)
                {
                    if (enter is not null)
                    {
                        throw new ArgumentException("Pipeline graph cannot contain multiple DnsEnter nodes.");
                    }

                    enter = script;
                }

                scriptsById[script.Id] = script;
                instances.Add(new ScriptInstance(script)
                {
                    graphObject = BuildGraphObject(nodeDto.GraphObject),
                });
            }

            if (enter is null)
            {
                throw new ArgumentException("Pipeline graph must contain a DnsEnter node.");
            }

            if (request.EnterId.HasValue && request.EnterId.Value != enter.Id)
            {
                throw new ArgumentException("Only DnsEnter can be configured as the graph entry node.");
            }

            foreach (var instance in instances)
            {
                if (instance.Script is not DnsScript script)
                {
                    continue;
                }

                instance.IsEnter = script.Id == enter.Id;
                var nodeDto = nodesById[script.Id];
                ResolveNodeLinks(script, nodeDto.Links, nodeDto.MultiLinks, scriptsById);
            }

            var graph = new ScriptGraph<DnsScript>(graphName, enter, instances, existingGraphId);
            graph.AttachNodes();
            return graph;
        }

        private static PipelineNodeDto ToNodeDto(
            ScriptInstance instance,
            DnsScript node,
            bool isEnter,
            Func<string, IReadOnlyList<string>?>? optionResolver = null)
        {
            var isMissing = node is MissingScriptPlaceholder;
            var (properties, links) = node is MissingScriptPlaceholder missing
                ? ExtractMissingMembers(missing)
                : ExtractNodeMembers(node, optionResolver);
            var actions = isMissing ? null : ExtractNodeActions(node);

            var graphObjectDto = new GraphObjectDto(
                VisibleName: instance.graphObject.VisibleName,
                X: instance.graphObject.Position.X,
                Y: instance.graphObject.Position.Y,
                Color: instance.graphObject.Color?.ToHex(),
                Description: instance.graphObject.Description);

            return new PipelineNodeDto(
                Id: node.Id,
                ScriptFullName: node is MissingScriptPlaceholder m ? m.MissingFullName : node.ScriptName(),
                IsEnter: isEnter,
                GraphObject: graphObjectDto,
                Properties: properties,
                Links: links,
                IsMissing: isMissing,
                Actions: actions);
        }

        private static IReadOnlyList<PipelineNodeActionDto>? ExtractNodeActions(object node)
        {
            var actions = new List<PipelineNodeActionDto>();
            foreach (var method in node.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                var attr = method.GetCustomAttribute<NodeActionAttribute>();
                if (attr is null)
                {
                    continue;
                }

                var parameters = method.GetParameters();
                if (parameters.Length > 1 || (parameters.Length == 1 && parameters[0].ParameterType != typeof(CancellationToken)))
                {
                    continue;
                }

                actions.Add(new PipelineNodeActionDto(
                    Name: method.Name,
                    Label: string.IsNullOrWhiteSpace(attr.Label) ? method.Name : attr.Label,
                    Description: attr.Description,
                    Confirm: attr.Confirm));
            }

            return actions.Count == 0 ? null : actions;
        }

        private static (IReadOnlyList<PipelineNodePropertyDto> Properties, IReadOnlyList<PipelineNodeLinkDto> Links)
            ExtractMissingMembers(MissingScriptPlaceholder missing)
        {
            var properties = new List<PipelineNodePropertyDto>();
            var links = new List<PipelineNodeLinkDto>
            {
                new("Next", "Next", missing.Next?.Id),
            };

            if (!string.IsNullOrWhiteSpace(missing.RawSerializedValues))
            {
                try
                {
                    using var doc = JsonDocument.Parse(missing.RawSerializedValues);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (string.Equals(prop.Name, "Next", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            var kind = prop.Value.ValueKind switch
                            {
                                JsonValueKind.True or JsonValueKind.False => "boolean",
                                JsonValueKind.Number => "number",
                                JsonValueKind.Array => "array",
                                _ => "string",
                            };
                            properties.Add(new PipelineNodePropertyDto(
                                Key: prop.Name,
                                Label: prop.Name,
                                Description: "Preserved value while script is unavailable",
                                ReadOnly: true,
                                Kind: kind,
                                ElementKind: string.Equals(kind, "array", StringComparison.Ordinal) ? "string" : null,
                                Value: prop.Value.Clone()));
                        }
                    }
                }
                catch (JsonException)
                {
                    // Ignore malformed preserved JSON
                }
            }

            return (properties, links);
        }

        private static string BuildMissingRawJson(SavePipelineNodeDto nodeDto)
        {
            var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (nodeDto.Properties is not null)
            {
                foreach (var (key, value) in nodeDto.Properties)
                {
                    payload[key] = value;
                }
            }

            if (nodeDto.Links is not null)
            {
                foreach (var (key, targetId) in nodeDto.Links)
                {
                    payload[key] = targetId;
                }
            }

            if (nodeDto.MultiLinks is not null)
            {
                foreach (var (key, targetIds) in nodeDto.MultiLinks)
                {
                    payload[key] = targetIds;
                }
            }

            return JsonSerializer.Serialize(payload, JsonOptions);
        }

        private static (IReadOnlyList<PipelineNodePropertyDto> Properties, IReadOnlyList<PipelineNodeLinkDto> Links)
            ExtractNodeMembers(DnsScript node, Func<string, IReadOnlyList<string>?>? optionResolver = null)
        {
            var properties = new List<PipelineNodePropertyDto>();
            var links = new List<PipelineNodeLinkDto>();

            foreach (var prop in ScriptManager<DnsScript>.GetScriptProperties(node.GetType()))
            {
                var attr = prop.GetCustomAttribute<PropertyAttribute>()!;

                if (ScriptManager<DnsScript>.IsSingleScriptLinkProperty(prop))
                {
                    links.Add(new PipelineNodeLinkDto(
                        Key: prop.Name,
                        Label: attr.Name ?? prop.Name,
                        TargetId: (prop.GetValue(node) as Script)?.Id));
                    continue;
                }

                if (ScriptManager<DnsScript>.IsMultiScriptLinkProperty(prop))
                {
                    var ids = ScriptManager<DnsScript>.EnumerateScriptLinks(prop, node)
                        .Select(s => (Guid?)s.Id)
                        .ToList();
                    links.Add(new PipelineNodeLinkDto(
                        Key: prop.Name,
                        Label: attr.Name ?? prop.Name,
                        TargetId: ids.FirstOrDefault(),
                        IsCollection: true,
                        TargetIds: ids));
                    continue;
                }

                var (kind, elementKind, options) = DescribePropertyType(prop.PropertyType);
                if (!string.IsNullOrWhiteSpace(attr.OptionSource) && optionResolver is not null)
                {
                    var dynamicOptions = optionResolver(attr.OptionSource);
                    if (dynamicOptions is not null)
                    {
                        kind = "enum";
                        elementKind = null;
                        options = dynamicOptions;
                    }
                }
                var rawValue = prop.GetValue(node);
                JsonElement? serializedValue = rawValue is null
                    ? null
                    : JsonSerializer.SerializeToElement(rawValue, prop.PropertyType, JsonOptions);

                properties.Add(new PipelineNodePropertyDto(
                    Key: prop.Name,
                    Label: attr.Name ?? prop.Name,
                    Description: attr.Description,
                    ReadOnly: attr.ReadOnly,
                    Kind: kind,
                    ElementKind: elementKind,
                    Value: serializedValue,
                    Options: options,
                    ShowOnNode: attr.ShowOnNode,
                    Live: attr.Live));
            }

            return (properties, links);
        }

        private static (string Kind, string? ElementKind, IReadOnlyList<string>? Options) DescribePropertyType(Type propertyType)
        {
            var underlying = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

            if (underlying != typeof(string) && typeof(IEnumerable).IsAssignableFrom(underlying))
            {
                var elementType = ResolveCollectionElementType(underlying);
                var underlyingElem = elementType is null ? null : Nullable.GetUnderlyingType(elementType) ?? elementType;
                if (underlyingElem?.IsEnum == true)
                {
                    return ("array", "enum", Enum.GetNames(underlyingElem));
                }

                var elementKind = underlyingElem is null ? "string" : GetScalarKind(underlyingElem);
                return ("array", elementKind, null);
            }

            if (underlying.IsEnum)
            {
                return ("enum", null, Enum.GetNames(underlying));
            }

            return (GetScalarKind(underlying), null, null);
        }

        private static Type? ResolveCollectionElementType(Type collectionType)
        {
            if (collectionType.IsArray)
            {
                return collectionType.GetElementType();
            }

            if (collectionType.IsGenericType)
            {
                var args = collectionType.GetGenericArguments();
                if (args.Length == 1)
                {
                    return args[0];
                }
            }

            var enumerableInterface = collectionType.GetInterfaces()
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            return enumerableInterface?.GetGenericArguments()[0];
        }

        private static string GetScalarKind(Type type)
        {
            var underlying = Nullable.GetUnderlyingType(type) ?? type;

            if (underlying == typeof(bool))
            {
                return "boolean";
            }

            if (underlying == typeof(byte)
                || underlying == typeof(sbyte)
                || underlying == typeof(short)
                || underlying == typeof(ushort)
                || underlying == typeof(int)
                || underlying == typeof(uint)
                || underlying == typeof(long)
                || underlying == typeof(ulong)
                || underlying == typeof(float)
                || underlying == typeof(double)
                || underlying == typeof(decimal))
            {
                return "number";
            }

            return "string";
        }

        private static GraphObject BuildGraphObject(GraphObjectDto? dto)
        {
            if (dto is null)
            {
                return new GraphObject();
            }

            NodeColor? parsedColor = null;
            if (!string.IsNullOrWhiteSpace(dto.Color))
            {
                if (!NodeColor.TryFromHex(dto.Color, out var color))
                {
                    throw new ArgumentException($"Invalid node color '{dto.Color}'. Expected #RRGGBB.");
                }

                parsedColor = color;
            }

            return new GraphObject
            {
                VisibleName = string.IsNullOrWhiteSpace(dto.VisibleName) ? null : dto.VisibleName.Trim(),
                Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim(),
                Color = parsedColor,
                Position = new Position
                {
                    X = dto.X,
                    Y = dto.Y,
                },
            };
        }

        private static void ApplyScalarProperties(
            DnsScript script,
            IReadOnlyDictionary<string, JsonElement?>? properties)
        {
            if (properties is null || properties.Count == 0)
            {
                return;
            }

            var lookup = new Dictionary<string, JsonElement?>(properties, StringComparer.OrdinalIgnoreCase);

            foreach (var prop in ScriptManager<DnsScript>.GetScriptProperties(script.GetType())
                .Where(p => p.CanWrite && !ScriptManager<DnsScript>.IsScriptLinkProperty(p)))
            {
                var attr = prop.GetCustomAttribute<PropertyAttribute>();
                if (attr?.ReadOnly == true)
                {
                    continue;
                }

                if (!lookup.TryGetValue(prop.Name, out var element))
                {
                    continue;
                }

                if (!element.HasValue || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    if (!prop.PropertyType.IsValueType || Nullable.GetUnderlyingType(prop.PropertyType) is not null)
                    {
                        prop.SetValue(script, null);
                    }
                    continue;
                }

                try
                {
                    var parsed = JsonSerializer.Deserialize(element.Value, prop.PropertyType, JsonOptions);
                    prop.SetValue(script, parsed);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
                {
                    throw new ArgumentException($"Invalid value for property '{prop.Name}' on '{script.ScriptName()}': {ex.Message}");
                }
            }
        }

        private static void ResolveNodeLinks(
            DnsScript script,
            IReadOnlyDictionary<string, Guid?>? links,
            IReadOnlyDictionary<string, IReadOnlyList<Guid?>?>? multiLinks,
            Dictionary<Guid, DnsScript> scriptsById)
        {
            var singleLookup = links is null
                ? null
                : new Dictionary<string, Guid?>(links, StringComparer.OrdinalIgnoreCase);

            var multiLookup = multiLinks is null
                ? null
                : new Dictionary<string, IReadOnlyList<Guid?>?>(multiLinks, StringComparer.OrdinalIgnoreCase);

            foreach (var prop in ScriptManager<DnsScript>.GetScriptProperties(script.GetType())
                .Where(p => p.CanWrite && ScriptManager<DnsScript>.IsScriptLinkProperty(p)))
            {
                if (ScriptManager<DnsScript>.IsMultiScriptLinkProperty(prop))
                {
                    var elemType = ScriptManager<DnsScript>.ResolveScriptLinkElementType(prop)!;
                    var resolved = new List<DnsScript>();

                    if (multiLookup is not null
                        && multiLookup.TryGetValue(prop.Name, out var targetIds)
                        && targetIds is not null)
                    {
                        foreach (var maybeId in targetIds)
                        {
                            if (maybeId is not Guid id)
                            {
                                continue;
                            }

                            if (!scriptsById.TryGetValue(id, out var targetScript))
                            {
                                throw new ArgumentException($"Link '{prop.Name}' on '{script.ScriptName()}' references unknown node '{id}'.");
                            }

                            if (!elemType.IsInstanceOfType(targetScript))
                            {
                                throw new ArgumentException($"Link '{prop.Name}' on '{script.ScriptName()}' cannot target '{targetScript.ScriptName()}'.");
                            }

                            resolved.Add(targetScript);
                        }
                    }

                    prop.SetValue(script, ScriptManager<DnsScript>.BuildScriptLinkCollection(prop.PropertyType, elemType, resolved));
                    continue;
                }

                if (singleLookup is null || !singleLookup.TryGetValue(prop.Name, out var targetId) || targetId is null)
                {
                    prop.SetValue(script, null);
                    continue;
                }

                if (!scriptsById.TryGetValue(targetId.Value, out var singleTarget))
                {
                    throw new ArgumentException($"Link '{prop.Name}' on '{script.ScriptName()}' references unknown node '{targetId.Value}'.");
                }

                if (!prop.PropertyType.IsInstanceOfType(singleTarget))
                {
                    throw new ArgumentException($"Link '{prop.Name}' on '{script.ScriptName()}' cannot target '{singleTarget.ScriptName()}'.");
                }

                prop.SetValue(script, singleTarget);
            }
        }
    }
}
