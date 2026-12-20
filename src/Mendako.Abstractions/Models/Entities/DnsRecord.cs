using System.Text.Json.Serialization;

namespace Mendako.Models
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum DnsRecordKind
    {
        A = 0,
        Aaaa = 1,
        CName = 2,
        Txt = 3,
        Mx = 4,
        Ns = 5,
        Ptr = 6,
        Srv = 7,
        Caa = 8,
        InterfaceA = 9,
        InterfaceAAAA = 10,
        Svcb = 11,
    }

    public class DnsRecord : Item
    {
        public Guid DnsZoneId { get; set; }

        public DnsZone? DnsZone { get; set; }

        public string Name { get; set; } = "@";

        public DnsRecordKind Type { get; set; } = DnsRecordKind.InterfaceA;

        public string Value { get; set; } = string.Empty;

        public int Ttl { get; set; } = 60;

        public ushort Priority { get; set; }

        public ushort Weight { get; set; }

        public ushort Port { get; set; }

        public bool Enabled { get; set; } = true;

        public bool IsSystemManaged { get; set; }
    }
}
