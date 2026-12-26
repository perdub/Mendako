using System.Net;
using System.Net.Sockets;
using System.Text;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Mendako.Services.Ingress;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Synthesizes RFC 9460 HTTPS (Type 65) and optional A/AAAA DNS responses pointing to Mendako Ingress
    /// (masked IPv6 HMAC + allocated IPv4 subnet + alt-port) and authorizes encrypted DNS clients in Tier 2 whitelist.
    /// </summary>
    [ScriptNode(
        Name = "HTTPS / SNI Proxy Target",
        Category = "Responses",
        Description = "Generates RFC 9460 HTTPS (Type 65) and optional A/AAAA records using SNI Proxy IPv4 subnet & masked IPv6 HMAC targets, and whitelists DoH/DoT/DoQ clients.")]
    public sealed class DnsHttpsRecordNode(
        ProxyEdgeHostedService? edgeService = null,
        NetworkInterfaceMonitorService? networkMonitor = null) : DnsScript
    {
        [Property(Name = "Use Ingress Proxy Targets", Description = "Fetch IPv4 subnet, masked IPv6 HMAC, and alt-port from mendako_ingress and whitelist client.")]
        public bool UseIngressProxyTargets { get; set; } = true;

        [Property(Name = "Authorize Encrypted DNS Clients", Description = "Automatically add DoH / DoT / DoQ client IP into Tier 2 SNI proxy whitelist.", ShowOnNode = true, Live = true)]
        public bool AuthorizeEncryptedClient { get; set; } = true;

        [Property(Name = "Allow Plain UDP/TCP Whitelist", Description = "Also allow non-encrypted DNS clients into Tier 2 whitelist (enable only on trusted LAN).")]
        public bool AllowPlainUdpWhitelist { get; set; } = false;

        [Property(Name = "Wildcard Client Token", Description = "Compute HMAC IP & whitelist entry for '*' instead of binding to the single queried domain.")]
        public bool WildcardClientToken { get; set; } = false;

        [Property(Name = "Whitelist TTL (Seconds)", Description = "Duration for Tier 2 DNS client authorization.")]
        public int WhitelistTtlSeconds { get; set; } = 300;

        [Property(Name = "Answer A / AAAA Queries", Description = "If enabled, also synthesizes A and AAAA responses pointing at the SNI Proxy targets.")]
        public bool AnswerAddressQueries { get; set; } = true;

        [Property(Name = "Empty NODATA if Family Missing", Description = "When Answer A / AAAA is enabled and a family has no proxy IP, return NOERROR NODATA instead of leaking via Next.")]
        public bool EmptyNodataWhenFamilyMissing { get; set; } = true;

        [Property(Name = "SVC Priority", Description = "HTTPS RR priority (1..65535 for ServiceMode, 0 for AliasMode).")]
        public int Priority { get; set; } = 1;

        [Property(Name = "Target Host", Description = "TargetName in HTTPS RR ('.' = self).")]
        public string TargetHost { get; set; } = ".";

        [Property(Name = "ALPN Protocols", Description = "ALPN identifiers advertised in HTTPS RR (e.g. h2, h3).")]
        public string[] AlpnProtocols { get; set; } = ["h2", "h3"];

        [Property(Name = "No Default ALPN", Description = "Sets no-default-alpn parameter in HTTPS RR.")]
        public bool NoDefaultAlpn { get; set; } = false;

        [Property(Name = "Alt Port Override", Description = "Optional HTTPS port= override (0 = auto-use configured Alt-TLS / Alt-QUIC port).")]
        public int AltPortOverride { get; set; } = 0;

        [Property(Name = "ECH Config (Base64)", Description = "Optional RFC 9460 ECHConfigList (base64) published as SvcParamKey 5 (ech=) in HTTPS/SVCB responses.")]
        public string? EchConfigBase64 { get; set; }

        [Property(Name = "Manual IPv4 Hints", Description = "Explicit IPv4 addresses used instead of/when Ingress IPv4 subnet is unset.")]
        public string[] ManualIpv4Hints { get; set; } = [];

        [Property(Name = "Manual IPv6 Hints", Description = "Explicit IPv6 addresses used instead of/when Ingress IPv6 HMAC is unset.")]
        public string[] ManualIpv6Hints { get; set; } = [];

        [Property(Name = "TTL (Seconds)", Description = "DNS record TTL for generated HTTPS / A / AAAA records.")]
        public int TtlSeconds { get; set; } = 60;

        [Property(Name = "Require Authorized Client", Description = "Require an active DnsContext.Client with AllowSniProxyAccess enabled; otherwise delegates to Next without proxy targets.")]
        public bool RequireAuthorizedClient { get; set; } = false;

        [Property(Name = "Continue To Next", Description = "Invoke Next after generating HTTPS / A / AAAA response.")]
        public bool ContinueToNext { get; set; } = false;

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var question = dnsContext.Request?.Questions.FirstOrDefault();
            if (question is null)
            {
                if (Next is not null)
                {
                    await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            var qType = question.RecordType;
            var handlesType = qType == RecordType.Https
                || qType == RecordType.SvcB
                || (AnswerAddressQueries && qType is RecordType.A or RecordType.Aaaa or RecordType.Any);

            if (!handlesType)
            {
                if (Next is not null)
                {
                    await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            var client = dnsContext.Client;
            var clientBlockedFromProxy = client is not null && (!client.Enabled || !client.AllowSniProxyAccess);
            if (RequireAuthorizedClient && (client is null || !client.Enabled || !client.AllowSniProxyAccess))
            {
                if (Next is not null)
                {
                    await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            if (clientBlockedFromProxy)
            {
                if (Next is not null)
                {
                    await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            var sni = WildcardClientToken ? null : dnsContext.NormalizedDomain;

            if (UseIngressProxyTargets && AuthorizeEncryptedClient && edgeService is not null)
            {
                var remoteIp = dnsContext.RemoteEndpoint?.Address;
                if (remoteIp is not null && CanAuthorizeTransport(dnsContext.TransportProtocol, remoteIp))
                {
                    edgeService.TryAllowClient(remoteIp, sni, WhitelistTtlSeconds);
                }
            }

            var ipv4s = ResolveIpv4Targets(sni);
            var ipv6s = ResolveIpv6Targets(sni);
            var ttl = Math.Max(0, TtlSeconds);
            var qName = question.Name;
            var response = dnsContext.CreateResponse(ReturnCode.NoError);
            var answered = false;

            if (qType is RecordType.Https or RecordType.SvcB or RecordType.Any)
            {
                var httpsRec = BuildHttpsRecord(qName, ttl, ipv4s, ipv6s);
                response.AnswerRecords.Add(httpsRec);
                answered = true;
            }

            if (AnswerAddressQueries && qType is RecordType.A or RecordType.Any)
            {
                foreach (var ip in ipv4s)
                {
                    response.AnswerRecords.Add(new ARecord(qName, ttl, ip));
                }
                answered = answered || ipv4s.Count > 0 || EmptyNodataWhenFamilyMissing;
            }

            if (AnswerAddressQueries && qType is RecordType.Aaaa or RecordType.Any)
            {
                foreach (var ip in ipv6s)
                {
                    response.AnswerRecords.Add(new AaaaRecord(qName, ttl, ip));
                }
                answered = answered || ipv6s.Count > 0 || EmptyNodataWhenFamilyMissing;
            }

            if (answered)
            {
                dnsContext.ResolutionSource = "SNI Proxy";
                dnsContext.Response = response;
                if (ContinueToNext && Next is not null)
                {
                    await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }

        private HttpsRecord BuildHttpsRecord(
            DomainName name,
            int ttl,
            IReadOnlyList<IPAddress> ipv4s,
            IReadOnlyList<IPAddress> ipv6s)
        {
            var svcPriority = (ushort)Math.Clamp(Priority, 0, ushort.MaxValue);
            var target = string.IsNullOrWhiteSpace(TargetHost) || string.Equals(TargetHost.Trim(), ".", StringComparison.Ordinal)
                ? DomainName.Root
                : DomainName.Parse(TargetHost.Trim());

            var parameters = new Dictionary<ServiceBindingParameterKey, ServiceBindingParameterBase>();
            if (svcPriority > 0)
            {
                var alpns = (AlpnProtocols ?? [])
                    .Select(a => a?.Trim())
                    .Where(a => !string.IsNullOrEmpty(a))
                    .Select(a => Encoding.ASCII.GetBytes(a!))
                    .ToArray();
                if (alpns.Length > 0)
                {
                    parameters[ServiceBindingParameterKey.ALPN] =
                        new UnknownServiceBindingParameter(ServiceBindingParameterKey.ALPN, EncodeAlpnWireValue(alpns));
                }

                if (NoDefaultAlpn)
                {
                    parameters[ServiceBindingParameterKey.NoDefaultALPN] = new NoDefaultALPNServiceBindingParameter();
                }

                ushort? port = null;
                if (AltPortOverride is > 0 and <= 65535)
                {
                    port = (ushort)AltPortOverride;
                }
                else if (UseIngressProxyTargets)
                {
                    port = edgeService?.GetConfiguredAltPort();
                }

                if (port is > 0)
                {
                    parameters[ServiceBindingParameterKey.Port] = new PortServiceBindingParameter(port.Value);
                }

                if (ipv4s.Count > 0)
                {
                    parameters[ServiceBindingParameterKey.IPv4Hint] =
                        new UnknownServiceBindingParameter(ServiceBindingParameterKey.IPv4Hint, EncodeIpHintsWireValue(ipv4s));
                }

                if (ipv6s.Count > 0)
                {
                    parameters[ServiceBindingParameterKey.IPv6Hint] =
                        new UnknownServiceBindingParameter(ServiceBindingParameterKey.IPv6Hint, EncodeIpHintsWireValue(ipv6s));
                }

                var echB64 = EchConfigBase64?.Trim();
                if (string.IsNullOrEmpty(echB64) && UseIngressProxyTargets)
                {
                    echB64 = edgeService?.GetConfiguredEchConfigBase64()?.Trim();
                }
                if (!string.IsNullOrEmpty(echB64))
                {
                    try
                    {
                        var echBytes = Convert.FromBase64String(echB64);
                        if (echBytes.Length > 0)
                        {
                            parameters[(ServiceBindingParameterKey)5] =
                                new UnknownServiceBindingParameter((ServiceBindingParameterKey)5, echBytes);
                        }
                    }
                    catch (FormatException)
                    {
                        // Ignore invalid base64 ECH config
                    }
                }
            }

            return new HttpsRecord(name, ttl, svcPriority, target, parameters);
        }

        private static byte[] EncodeAlpnWireValue(byte[][] alpns)
        {
            using var ms = new MemoryStream();
            foreach (var proto in alpns)
            {
                if (proto.Length is > 0 and <= byte.MaxValue)
                {
                    ms.WriteByte((byte)proto.Length);
                    ms.Write(proto, 0, proto.Length);
                }
            }
            return ms.ToArray();
        }

        private static byte[] EncodeIpHintsWireValue(IReadOnlyList<IPAddress> ips)
        {
            using var ms = new MemoryStream();
            foreach (var ip in ips)
            {
                var bytes = ip.GetAddressBytes();
                ms.Write(bytes, 0, bytes.Length);
            }
            return ms.ToArray();
        }

        private IReadOnlyList<IPAddress> ResolveIpv4Targets(string? sni)
        {
            var result = new List<IPAddress>();

            if (UseIngressProxyTargets && edgeService is not null)
            {
                var v4 = edgeService.TryComputeIpv4Target(sni);
                if (v4 is not null && v4.AddressFamily == AddressFamily.InterNetwork)
                {
                    result.Add(v4);
                }
            }

            if (result.Count == 0)
            {
                foreach (var selector in GetPlugins<DnsInterfaceIpSelector>())
                {
                    result.AddRange(selector.GetAddresses(RecordType.A));
                }
            }

            if (result.Count == 0)
            {
                foreach (var raw in ManualIpv4Hints ?? [])
                {
                    if (IPAddress.TryParse(raw?.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                    {
                        result.Add(ip);
                    }
                }
            }

            if (result.Count == 0 && !UseIngressProxyTargets && networkMonitor is not null)
            {
                result.AddRange(Mendako.Utils.NetworkAddressClassifier.GetPublicIpAddresses(networkMonitor)
                    .Select(raw => IPAddress.TryParse(raw, out var ip) ? ip : null)
                    .OfType<IPAddress>()
                    .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork));
            }

            return result.Distinct().ToList();
        }

        private IReadOnlyList<IPAddress> ResolveIpv6Targets(string? sni)
        {
            var result = new List<IPAddress>();

            if (UseIngressProxyTargets && edgeService is not null)
            {
                var v6 = edgeService.TryComputeIpv6Token(sni);
                if (v6 is not null && v6.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    result.Add(v6);
                }
            }

            if (result.Count == 0)
            {
                foreach (var selector in GetPlugins<DnsInterfaceIpSelector>())
                {
                    result.AddRange(selector.GetAddresses(RecordType.Aaaa));
                }
            }

            if (result.Count == 0)
            {
                foreach (var raw in ManualIpv6Hints ?? [])
                {
                    if (IPAddress.TryParse(raw?.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
                    {
                        result.Add(ip);
                    }
                }
            }

            return result.Distinct().ToList();
        }

        private bool CanAuthorizeTransport(TransportProtocol transport, IPAddress remoteIp)
        {
            if (transport is TransportProtocol.Https or TransportProtocol.Tls or TransportProtocol.Quic)
            {
                return true;
            }

            return AllowPlainUdpWhitelist || IPAddress.IsLoopback(remoteIp);
        }
    }
}
