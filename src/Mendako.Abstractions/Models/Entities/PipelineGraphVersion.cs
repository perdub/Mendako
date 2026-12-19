namespace Mendako.Models
{
    public class PipelineGraphVersion : Item
    {
        public Guid PipelineGraphId { get; set; }

        public PipelineGraph? PipelineGraph { get; set; }

        public int VersionNumber { get; set; }

        public string GraphHash { get; set; } = string.Empty;

        public string SnapshotJson { get; set; } = string.Empty;

        public byte[] SnapshotCompressed { get; set; } = [];

        public string? Note { get; set; }

        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    }
}
