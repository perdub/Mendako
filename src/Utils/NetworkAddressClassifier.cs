using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Mendako.DTOs;
using Mendako.Models;
using Mendako.Services;

namespace Mendako.Utils
{
    public static class NetworkAddressClassifier
    {
        private static readonly string[] VirtualNamePrefixes =
        [
            "docker", "veth", "br-", "virbr", "services", "vEthernet",
            "tun", "tap", "utun", "wg", "zt", "tailscale", "cni", "flannel", "cilium", "kube"
        ];

        private static readonly string[] VirtualDescMarkers =
        [
            "virtual", "hyper-v", "loopback", "docker", "wsl", "vmware", "virtualbox"
        ];

        public static StatusInterfaceDto ClassifyInterface(NetworkInterfaceInfo iface)
        {
            var isLoopback = string.Equals(iface.Type, "Loopback", StringComparison.OrdinalIgnoreCase)
                || string.Equals(iface.Name, "lo", StringComparison.OrdinalIgnoreCase);

            var isVirtualName = VirtualNamePrefixes.Any(p =>
                iface.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            var isVirtualDesc = VirtualDescMarkers.Any(m =>
                iface.Description.Contains(m, StringComparison.OrdinalIgnoreCase));

            var isVirtual = isLoopback || isVirtualName || isVirtualDesc;
            var category = GetCategory(isLoopback, isVirtual);

            var addresses = iface.UnicastAddresses
                .Select(ParseAddress)
                .OfType<StatusAddressDto>()
                .ToList();

            return new StatusInterfaceDto(
                Name: iface.Name,
                Description: iface.Description,
                Type: iface.Type,
                Status: iface.Status,
                Category: category,
                IsVirtual: isVirtual,
                Addresses: addresses);
        }

        public static IReadOnlyList<string> GetPublicIpAddresses(NetworkInterfaceMonitorService networkMonitor)
        {
            var rawInterfaces = networkMonitor.CurrentInterfaces;
            if (rawInterfaces.Count == 0)
            {
                rawInterfaces = networkMonitor.ScanAndLogInterfaces();
            }

            return rawInterfaces
                .Select(ClassifyInterface)
                .Where(i => string.Equals(i.Category, "primary", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(i.Status, "Up", StringComparison.OrdinalIgnoreCase))
                .SelectMany(i => i.Addresses)
                .Where(a => string.Equals(a.Scope, "public", StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Address)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string GetCategory(bool isLoopback, bool isVirtual)
        {
            if (isLoopback)
            {
                return "loopback";
            }

            return isVirtual ? "virtual" : "primary";
        }

        private static StatusAddressDto? ParseAddress(string raw)
        {
            var slashIdx = raw.IndexOf('/', StringComparison.Ordinal);
            var ipPart = slashIdx >= 0 ? raw[..slashIdx] : raw;
            var prefix = slashIdx >= 0 && int.TryParse(raw[(slashIdx + 1)..], CultureInfo.InvariantCulture, out var p)
                ? p
                : 0;

            if (!IPAddress.TryParse(ipPart, out var ip))
            {
                return null;
            }

            var family = ip.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
            var scope = ClassifyAddressScope(ip);

            return new StatusAddressDto(ip.ToString(), prefix, family, scope);
        }

        private static string ClassifyAddressScope(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip))
            {
                return "loopback";
            }

            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal)
                {
                    return "link-local";
                }

                var bytes = ip.GetAddressBytes();
                return (bytes[0] & 0xFE) == 0xFC ? "private" : "public";
            }

            var v4 = ip.GetAddressBytes();
            if (v4[0] == 10
                || (v4[0] == 172 && v4[1] >= 16 && v4[1] <= 31)
                || (v4[0] == 192 && v4[1] == 168)
                || (v4[0] == 100 && v4[1] >= 64 && v4[1] <= 127))
            {
                return "private";
            }

            if (v4[0] == 169 && v4[1] == 254)
            {
                return "link-local";
            }

            return "public";
        }
    }
}
