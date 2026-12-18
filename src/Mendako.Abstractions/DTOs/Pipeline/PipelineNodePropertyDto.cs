using System.Text.Json;

namespace Mendako.DTOs
{
    public sealed record PipelineNodePropertyDto(
        string Key,
        string Label,
        string? Description,
        bool ReadOnly,
        string Kind,
        string? ElementKind,
        JsonElement? Value,
        IReadOnlyList<string>? Options = null,
        bool ShowOnNode = false,
        bool Live = false);
}
