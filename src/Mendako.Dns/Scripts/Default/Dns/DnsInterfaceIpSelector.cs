using System.Net;
using System.Net.Sockets;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Mendako.Utils;

namespace Mendako.Scripts.Default.Dns
{
    public enum InterfaceIpSelectionMode
    {
        AutoPrimary = 0,
        ByInterfaceName = 1,
        Manual = 2,
    }

    public enum InterfaceIpFamilyMode
    {
        Both = 0,
        Ipv4Only = 1,
        Ipv6Only = 2,
    }

    public enum InterfaceIpScopeMode
    {
        AllNonLoopback = 0,
        PublicOnly = 1,
        PrivateOnly = 2,
    }

    /// <summary>
    /// Selects live IPv4/IPv6 addresses from host network interfaces.
    /// Can be queried by other nodes via <c>GetPlugins&lt;DnsInterfaceIpSelector&gt;()</c> or write A/AAAA responses directly.
    /// </summary>
    [ScriptNode(Name = "Interface / Manual IP", Category = "Responses", Description = "Selects host interface IPs (AutoPrimary / ByInterfaceName) or Manual IPs. Can emit A/AAAA directly or supply DnsResponseGenerator.")]
    public sealed class DnsInterfaceIpSelector(NetworkInterfaceMonitorService? networkMonitor = null) : DnsScript
    {
        [Property(Name = "Selection Mode", Description = "Automatically pick primary interfaces, filter by Interface Name, or use Manual IPs.", ShowOnNode = true, Live = true)]
        public InterfaceIpSelectionMode SelectionMode { get; set; } = InterfaceIpSelectionMode.AutoPrimary;

        [Property(Name = "Interface Name", Description = "Interface name when Selection Mode is ByInterfaceName (e.g. eth0, ens3).")]
        public string InterfaceName { get; set; } = string.Empty;

        [Property(Name = "Manual IPs", Description = "Explicit IPv4/IPv6 addresses used when Selection Mode is Manual.")]
        public string[] ManualIps { get; set; } = [];

        [Property(Name = "Address Family", Description = "Filter selected interface addresses by IP family.")]
        public InterfaceIpFamilyMode AddressFamilyMode { get; set; } = InterfaceIpFamilyMode.Both;

        [Property(Name = "Address Scope", Description = "Filter addresses by scope (AllNonLoopback, PublicOnly, PrivateOnly).")]
        public InterfaceIpScopeMode ScopeMode { get; set; } = InterfaceIpScopeMode.AllNonLoopback;

        [Property(Name = "Write Response", Description = "When enabled, emits A/AAAA records for the selected interface IP(s).")]
        public bool WriteResponse { get; set; } = false;

        [Property(Name = "TTL (Seconds)", Description = "TTL for generated records when Write Response is enabled.")]
        public int TtlSeconds { get; set; } = 60;

        public IReadOnlyList<IPAddress> GetAddresses(RecordType recordType)
        {
            if (SelectionMode == InterfaceIpSelectionMode.Manual)
            {
                var manual = new List<IPAddress>();
                foreach (var raw in ManualIps ?? [])
                {
                    if (!IPAddress.TryParse(raw?.Trim(), out var ip))
                    {
                        continue;
                    }

                    if (ip.AddressFamily == AddressFamily.InterNetwork
                        && AddressFamilyMode != InterfaceIpFamilyMode.Ipv6Only
                        && recordType is RecordType.A or RecordType.Any)
                    {
                        manual.Add(ip);
                    }
                    else if (ip.AddressFamily == AddressFamily.InterNetworkV6
                        && AddressFamilyMode != InterfaceIpFamilyMode.Ipv4Only
                        && recordType is RecordType.Aaaa or RecordType.Any)
                    {
                        manual.Add(ip);
                    }
                }

                return manual.Distinct().ToList();
            }

            if (networkMonitor is null)
            {
                return [];
            }

            var interfaces = networkMonitor.CurrentInterfaces;
            if (interfaces.Count == 0)
            {
                interfaces = networkMonitor.ScanAndLogInterfaces();
            }

            var classified = interfaces.Select(NetworkAddressClassifier.ClassifyInterface);

            var filteredInterfaces = SelectionMode == InterfaceIpSelectionMode.ByInterfaceName && !string.IsNullOrWhiteSpace(InterfaceName)
                ? classified.Where(i => string.Equals(i.Name, InterfaceName.Trim(), StringComparison.OrdinalIgnoreCase))
                : classified.Where(i => string.Equals(i.Category, "primary", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(i.Status, "Up", StringComparison.OrdinalIgnoreCase));

            var results = new List<IPAddress>();
            foreach (var iface in filteredInterfaces)
            {
                foreach (var addr in iface.Addresses)
                {
                    if (string.Equals(addr.Scope, "loopback", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(addr.Scope, "link-local", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (ScopeMode == InterfaceIpScopeMode.PublicOnly && !string.Equals(addr.Scope, "public", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (ScopeMode == InterfaceIpScopeMode.PrivateOnly && !string.Equals(addr.Scope, "private", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!IPAddress.TryParse(addr.Address, out var ip))
                    {
                        continue;
                    }

                    if (ip.AddressFamily == AddressFamily.InterNetwork
                        && AddressFamilyMode != InterfaceIpFamilyMode.Ipv6Only
                        && recordType is RecordType.A or RecordType.Any)
                    {
                        results.Add(ip);
                    }
                    else if (ip.AddressFamily == AddressFamily.InterNetworkV6
                        && AddressFamilyMode != InterfaceIpFamilyMode.Ipv4Only
                        && recordType is RecordType.Aaaa or RecordType.Any)
                    {
                        results.Add(ip);
                    }
                }
            }

            return results.Distinct().ToList();
        }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            if (WriteResponse)
            {
                var question = dnsContext.Request?.Questions.FirstOrDefault();
                var qName = question?.Name ?? DomainName.Root;
                var qType = question?.RecordType ?? RecordType.A;

                if (qType is RecordType.A or RecordType.Aaaa or RecordType.Any)
                {
                    var ips = GetAddresses(qType);
                    if (ips.Count > 0)
                    {
                        var response = dnsContext.CreateResponse(ReturnCode.NoError);
                        var ttl = Math.Max(0, TtlSeconds);
                        foreach (var ip in ips)
                        {
                            response.AnswerRecords.Add(ip.AddressFamily == AddressFamily.InterNetworkV6
                                ? new AaaaRecord(qName, ttl, ip)
                                : new ARecord(qName, ttl, ip));
                        }

                        dnsContext.Response = response;
                        return;
                    }
                }
            }

            if (Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
