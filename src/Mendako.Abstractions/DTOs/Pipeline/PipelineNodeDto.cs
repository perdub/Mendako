using System.Text.Json.Serialization;

namespace Mendako.DTOs
{
    public sealed record PipelineNodeDto(
        Guid Id,
        string ScriptFullName,
        bool IsEnter,
        GraphObjectDto GraphObject,
        IReadOnlyList<PipelineNodePropertyDto> Properties,
        IReadOnlyList<PipelineNodeLinkDto> Links,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        bool IsMissing = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<PipelineNodeActionDto>? Actions = null);
}
