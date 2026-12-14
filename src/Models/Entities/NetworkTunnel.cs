namespace Mendako.Models
{
    public class NetworkTunnel : Item
    {
        public string Name { get; set; } = string.Empty;

        public bool Enabled { get; set; } = true;

        public string Protocol { get; set; } = "both";

        public string ListenAddress { get; set; } = "0.0.0.0";

        public int ListenPort { get; set; }

        public string Target { get; set; } = string.Empty;

        public string? OutboundBind { get; set; }

        public string ProxyProtocol { get; set; } = "none";

        public int ConnectTimeoutSecs { get; set; } = 5;

        public int IdleTimeoutSecs { get; set; } = 3600;

        public bool TcpNoDelay { get; set; } = true;

        public bool TcpKeepAlive { get; set; } = true;
    }
}
