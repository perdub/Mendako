using Mendako.Models;

namespace Mendako.Scripts.Source
{
    public abstract class ScriptSource : Item
    {
        public string ScriptName { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        public bool Enabled { get; set; } = true;

        public Guid? ActiveVersionId { get; set; }

        public string? LastCompileError { get; set; }

        public ICollection<ScriptVersion> Versions { get; set; } = new List<ScriptVersion>();
    }
}
