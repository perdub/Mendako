using Mendako.Models;

namespace Mendako.Scripts.Source
{
    public abstract class ScriptSource : Item
    {
        public string ScriptName { get; set; }
        public string Description { get; set; }
    }
}
