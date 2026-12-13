using Mendako.Models;

namespace Mendako.Scripts.Source
{
    public class ScriptVersion : Item
    {
        public Guid ScriptSourceId { get; set; }

        public ScriptSource? ScriptSource { get; set; }

        public int VersionNumber { get; set; }

        public string SourceCode { get; set; } = string.Empty;

        public string ContentHash { get; set; } = string.Empty;

        public string? Note { get; set; }

        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    }
}
