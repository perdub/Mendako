using Mendako.Models;
using Microsoft.EntityFrameworkCore;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace Mendako.Services
{
    public sealed class NetworkInterfaceMonitorService(
        ILogger<NetworkInterfaceMonitorService> logger,
        IServiceProvider? serviceProvider = null) : BackgroundService
    {
        private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(1);
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        private IReadOnlyList<NetworkInterfaceInfo> _interfaces = [];
        private string? _lastPersistedSignature;

        public IReadOnlyList<NetworkInterfaceInfo> CurrentInterfaces => Volatile.Read(ref _interfaces);

        public IReadOnlyList<NetworkInterfaceInfo> ScanAndLogInterfaces()
        {
            var snapshot = CollectInterfaces();
            Interlocked.Exchange(ref _interfaces, snapshot);

            logger.LogDebug("Detected {Count} network interface(s):", snapshot.Count);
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

                logger.LogDebug(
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
            var initial = ScanAndLogInterfaces();
            await PersistSnapshotAsync(initial, stoppingToken).ConfigureAwait(false);

            using var timer = new PeriodicTimer(ScanInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    var snapshot = ScanAndLogInterfaces();
                    await PersistSnapshotAsync(snapshot, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "NetworkInterfaceMonitorService stopped.");
            }
        }

        public async Task PersistSnapshotAsync(
            IReadOnlyList<NetworkInterfaceInfo> snapshot,
            CancellationToken cancellationToken = default)
        {
            if (serviceProvider is null)
            {
                return;
            }

            var signature = string.Join('|', snapshot
                .OrderBy(i => i.Id, StringComparer.Ordinal)
                .Select(i =>
                    $"{i.Id}:{i.Name}:{i.Type}:{i.Status}:{i.MacAddress}:{string.Join(',', i.UnicastAddresses)}:{string.Join(',', i.GatewayAddresses)}:{string.Join(',', i.DnsAddresses)}"));

            if (string.Equals(signature, _lastPersistedSignature, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                await using var scope = serviceProvider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetService<AppContext>();
                if (db is null)
                {
                    return;
                }

                var nodeName = Environment.MachineName;
                var now = DateTime.UtcNow;

                var existing = await db.NetworkInterfaces
                    .Where(x => x.NodeName == nodeName)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var byId = existing.ToDictionary(x => x.InterfaceId, StringComparer.Ordinal);
                var seenIds = new HashSet<string>(StringComparer.Ordinal);

                foreach (var iface in snapshot)
                {
                    seenIds.Add(iface.Id);
                    var unicastJson = JsonSerializer.Serialize(iface.UnicastAddresses, JsonOptions);
                    var gatewayJson = JsonSerializer.Serialize(iface.GatewayAddresses, JsonOptions);
                    var dnsJson = JsonSerializer.Serialize(iface.DnsAddresses, JsonOptions);

                    if (byId.TryGetValue(iface.Id, out var entity))
                    {
                        entity.Name = iface.Name;
                        entity.Description = iface.Description;
                        entity.Type = iface.Type;
                        entity.OperationalStatus = iface.Status;
                        entity.MacAddress = iface.MacAddress;
                        entity.UnicastAddressesJson = unicastJson;
                        entity.GatewayAddressesJson = gatewayJson;
                        entity.DnsAddressesJson = dnsJson;
                        entity.LastSeenUtc = now;
                        entity.UpdatedAtUtc = now;
                    }
                    else
                    {
                        await db.NetworkInterfaces.AddAsync(new HostNetworkInterface
                        {
                            NodeName = nodeName,
                            InterfaceId = iface.Id,
                            Name = iface.Name,
                            Description = iface.Description,
                            Type = iface.Type,
                            OperationalStatus = iface.Status,
                            MacAddress = iface.MacAddress,
                            UnicastAddressesJson = unicastJson,
                            GatewayAddressesJson = gatewayJson,
                            DnsAddressesJson = dnsJson,
                            LastSeenUtc = now,
                            UpdatedAtUtc = now,
                        }, cancellationToken).ConfigureAwait(false);
                    }
                }

                var stale = existing.Where(x => !seenIds.Contains(x.InterfaceId)).ToList();
                if (stale.Count > 0)
                {
                    db.NetworkInterfaces.RemoveRange(stale);
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                _lastPersistedSignature = signature;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to persist network interface snapshot to database.");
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
