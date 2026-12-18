using System.Text.Json.Serialization;

namespace Mendako.DTOs
{
    public sealed record CompileScriptResponse(
        bool Success,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? CompiledTypes = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Error = null);
}
