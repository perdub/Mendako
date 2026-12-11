using Mendako.Models;
using System.Net.NetworkInformation;

namespace Mendako.Services
{
    public sealed class NetworkInterfaceMonitorService(
        ILogger<NetworkInterfaceMonitorService> logger) : BackgroundService
    {
        private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(1);

        private IReadOnlyList<NetworkInterfaceInfo> _interfaces = [];

        public IReadOnlyList<NetworkInterfaceInfo> CurrentInterfaces => Volatile.Read(ref _interfaces);

        public IReadOnlyList<NetworkInterfaceInfo> ScanAndLogInterfaces()
        {
            var snapshot = CollectInterfaces();
            Interlocked.Exchange(ref _interfaces, snapshot);

            logger.LogInformation("Detected {Count} network interface(s):", snapshot.Count);
            foreach (var iface in snapshot)
            {
                var addresses = iface.UnicastAddresses.Count > 0
                    ? string.Join(", ", iface.UnicastAddresses)
                    : "none";
                var gateways = iface.GatewayAddresses.Count > 0
                    ? string.Join(", ", iface.GatewayAddresses)
                    : "none";
                var dns = iface.DnsAddresses.Count > 0
                    ? string.Join(", ", iface.DnsAddresses)
                    : "none";

                logger.LogInformation(
                    "Interface '{Name}' ({Type}, {Status}) | MAC={Mac} | IPs=[{IPs}] | GW=[{Gateways}] | DNS=[{Dns}] | Desc={Description}",
                    iface.Name,
                    iface.Type,
                    iface.Status,
                    iface.MacAddress ?? "none",
                    addresses,
                    gateways,
                    dns,
                    iface.Description);
            }

            return snapshot;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            ScanAndLogInterfaces();

            using var timer = new PeriodicTimer(ScanInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    ScanAndLogInterfaces();
                }
            }
            catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "NetworkInterfaceMonitorService stopped.");
            }
        }

        private List<NetworkInterfaceInfo> CollectInterfaces()
        {
            var result = new List<NetworkInterfaceInfo>();

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                result.Add(ReadInterfaceInfo(nic));
            }

            return result;
        }

        private NetworkInterfaceInfo ReadInterfaceInfo(NetworkInterface nic)
        {
            var mac = FormatMac(nic);
            var unicast = new List<string>();
            var gateways = new List<string>();
            var dns = new List<string>();

            try
            {
                var ipProps = nic.GetIPProperties();

                foreach (var addr in ipProps.UnicastAddresses)
                {
                    unicast.Add($"{addr.Address}/{addr.PrefixLength}");
                }

                foreach (var gw in ipProps.GatewayAddresses)
                {
                    gateways.Add(gw.Address.ToString());
                }

                foreach (var dnsAddr in ipProps.DnsAddresses)
                {
                    dns.Add(dnsAddr.ToString());
                }
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
            {
                logger.LogDebug(ex, "Failed to read IP properties for interface '{Name}'.", nic.Name);
            }

            return new NetworkInterfaceInfo(
                Id: nic.Id,
                Name: nic.Name,
                Description: nic.Description,
                Type: nic.NetworkInterfaceType.ToString(),
                Status: nic.OperationalStatus.ToString(),
                MacAddress: mac,
                UnicastAddresses: unicast,
                GatewayAddresses: gateways,
                DnsAddresses: dns);
        }

        private static string? FormatMac(NetworkInterface nic)
        {
            try
            {
                var bytes = nic.GetPhysicalAddress().GetAddressBytes();
                return bytes.Length == 0
                    ? null
                    : string.Join(':', bytes.Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
            {
                return null;
            }
        }
    }
}
