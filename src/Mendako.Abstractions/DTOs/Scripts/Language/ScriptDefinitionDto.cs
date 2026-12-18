using System.Text.Json.Serialization;

namespace Mendako.DTOs
{
    public sealed record ScriptDefinitionDto(
        string Kind,
        int StartLine,
        int StartColumn,
        int EndLine,
        int EndColumn,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? SymbolName = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? PreviewCode = null);
}
