namespace Mendako.Models
{
    public class SniRoute : Item
    {
        public string Name { get; set; } = string.Empty;

        public bool Enabled { get; set; } = true;

        public int Priority { get; set; } = 100;

        public string Pattern { get; set; } = string.Empty;

        public Guid? DomainListId { get; set; }

        public string Protocols { get; set; } = "http,tls,quic";

        public string? Target { get; set; }

        public string Mode { get; set; } = "direct";

        public string ProxyProtocol { get; set; } = "none";

        public string? OutboundBind { get; set; }

        public int ConnectTimeoutSecs { get; set; } = 5;

        public int IdleTimeoutSecs { get; set; } = 3600;

        public bool RequireAuth { get; set; } = false;
    }
}
