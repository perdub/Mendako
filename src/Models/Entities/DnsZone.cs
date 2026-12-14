namespace Mendako.Models
{
    public class DnsZone : Item
    {
        public string Name { get; set; } = string.Empty;

        public string PrimaryNs { get; set; } = string.Empty;

        public string AdminEmail { get; set; } = string.Empty;

        public uint Serial { get; set; } = 1;

        public int Refresh { get; set; } = 3600;

        public int Retry { get; set; } = 600;

        public int Expire { get; set; } = 604800;

        public int MinimumTtl { get; set; } = 60;

        public bool Enabled { get; set; } = true;

        public List<DnsRecord> Records { get; set; } = [];
    }
}
