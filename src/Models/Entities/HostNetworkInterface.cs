namespace Mendako.Models
{
    public class HostNetworkInterface : Item
    {
        public string NodeName { get; set; } = string.Empty;

        public string InterfaceId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        public string Type { get; set; } = string.Empty;

        public string OperationalStatus { get; set; } = string.Empty;

        public string? MacAddress { get; set; }

        public string UnicastAddressesJson { get; set; } = "[]";

        public string GatewayAddressesJson { get; set; } = "[]";

        public string DnsAddressesJson { get; set; } = "[]";

        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    }
}
