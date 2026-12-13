using Mendako.Models;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using System.ComponentModel.DataAnnotations.Schema;

namespace Mendako.Scripts
{
    public class ScriptInstance : Item
    {
        public Guid PipelineGraphId { get; set; }

        public PipelineGraph? PipelineGraph { get; set; }

        public GraphObject graphObject { get; set; } = new GraphObject();

        public string SerializedValues { get; set; } = "";

        public string FullName { get; set; } = string.Empty;

        public bool IsEnter { get; set; }

        [NotMapped]
        public Script? Script { get; set; }

        public ScriptInstance()
        {
            
        }

        public ScriptInstance(Script script)
        {
            FullName = script is MissingScriptPlaceholder missing
                ? missing.MissingFullName
                : script.GetType().FullName!;
            Id = script.Id;
            Script = script;
        }

        public void Serialize<T>(ScriptManager<T> manager) where T : Script
        {
            SerializedValues = manager.SerializeScript((T)Script!);
        }

        public Script Deserialize<T>(ScriptManager<T> manager) where T : Script
        {
            var script = manager.DeserializeScript(FullName, SerializedValues);
            script.Id = Id;
            Script = script;
            return script;
        }
    }
}
