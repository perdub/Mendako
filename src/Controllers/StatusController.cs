using Mendako.DTOs;
using Mendako.Models;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Mendako.Utils;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/status")]
    public class StatusController(
        GraphManager<DnsScript> graphManager,
        ScriptManager<DnsScript> scriptManager,
        NetworkInterfaceMonitorService networkMonitor,
        AppRuntimeInfo runtimeInfo) : ControllerBase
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

        [HttpGet]
        public ActionResult<ServiceStatusDto> Get()
        {
            var nodes = graphManager.CurrentGraph.GetAllNodes();
            var scripts = scriptManager.GetScripts().ToList();
            var now = DateTime.UtcNow;
            var (version, commit) = runtimeInfo.GetVersionInfo();

            var rawInterfaces = networkMonitor.CurrentInterfaces;
            if (rawInterfaces.Count == 0)
            {
                rawInterfaces = networkMonitor.ScanAndLogInterfaces();
            }

            var interfaces = rawInterfaces
                .Select(ClassifyInterface)
                .OrderBy(i => i.Category switch
                {
                    "primary" => 0,
                    "virtual" => 1,
                    _ => 2,
                })
                .ThenByDescending(i => string.Equals(i.Status, "Up", StringComparison.OrdinalIgnoreCase))
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Ok(new ServiceStatusDto(
                Service: "Mendako DNS",
                Status: "running",
                Version: version,
                Commit: commit,
                StartedAtUtc: runtimeInfo.StartedAtUtc,
                UptimeSeconds: Math.Max(0, (now - runtimeInfo.StartedAtUtc).TotalSeconds),
                Transports: ["UDP :53", "TCP :53", "DoH /dns-query"],
                PipelineNodeCount: nodes.Count,
                DiscoveredScriptCount: scripts.Count,
                Interfaces: interfaces,
                UtcTime: now));
        }

        private static StatusInterfaceDto ClassifyInterface(NetworkInterfaceInfo iface)
        {
            var isLoopback = string.Equals(iface.Type, "Loopback", StringComparison.OrdinalIgnoreCase)
                || string.Equals(iface.Name, "lo", StringComparison.OrdinalIgnoreCase);

            var isVirtualName = VirtualNamePrefixes.Any(p =>
                iface.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            var isVirtualDesc = VirtualDescMarkers.Any(m =>
                iface.Description.Contains(m, StringComparison.OrdinalIgnoreCase));

            var isVirtual = isLoopback || isVirtualName || isVirtualDesc;
            var category = isLoopback ? "loopback" : isVirtual ? "virtual" : "primary";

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

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal)
                {
                    return "link-local";
                }

                var bytes = ip.GetAddressBytes();
                if ((bytes[0] & 0xFE) == 0xFC)
                {
                    return "private";
                }

                return "public";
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
