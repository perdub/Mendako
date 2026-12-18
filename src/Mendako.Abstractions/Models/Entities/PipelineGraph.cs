using Mendako.Scripts;

namespace Mendako.Models
{
    public class PipelineGraph : Item
    {
        public string Name { get; set; } = string.Empty;

        public string ScriptType { get; set; } = string.Empty;

        public Guid? ActiveVersionId { get; set; }

        public string? DraftJson { get; set; }

        public ICollection<ScriptInstance> ScriptInstances { get; set; } = new List<ScriptInstance>();

        public ICollection<PipelineGraphVersion> Versions { get; set; } = new List<PipelineGraphVersion>();
    }
}
