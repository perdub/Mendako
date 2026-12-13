using Mendako.Scripts;

namespace Mendako.Models
{
    public class PipelineGraph : Item
    {
        public string Name { get; set; } = string.Empty;

        public string ScriptType { get; set; } = string.Empty;

        public ICollection<ScriptInstance> ScriptInstances { get; set; } = new List<ScriptInstance>();
    }
}
