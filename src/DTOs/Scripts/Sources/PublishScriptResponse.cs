using System.Text.Json.Serialization;

namespace Mendako.DTOs
{
    public sealed record PublishScriptResponse(
        bool Success,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        ScriptVersionDto? Version = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? CompiledTypes = null,
        bool FromCache = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Error = null);
}
