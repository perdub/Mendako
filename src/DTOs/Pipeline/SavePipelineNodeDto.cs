using System.Text.Json;

namespace Mendako.DTOs
{
    public sealed record SavePipelineNodeDto(
        Guid Id,
        string ScriptFullName,
        GraphObjectDto GraphObject,
        IReadOnlyDictionary<string, JsonElement?>? Properties,
        IReadOnlyDictionary<string, Guid?>? Links,
        IReadOnlyDictionary<string, IReadOnlyList<Guid?>?>? MultiLinks = null);
}
