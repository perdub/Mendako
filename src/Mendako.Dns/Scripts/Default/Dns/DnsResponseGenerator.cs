using System.Net;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Mendako.Utils;

namespace Mendako.Scripts.Default.Dns
{
    public enum ResponseGenerationMode
    {
        Records = 0,
        NxDomain = 1,
        Refused = 2,
        NullIp = 3,
        EmptyNoError = 4,
    }

    /// <summary>
    /// Generates DNS responses containing one or multiple resource records (A, AAAA, CNAME, TXT, MX, NS, PTR, SRV, CAA, or live interface IPs),
    /// or block/status responses (NXDOMAIN, REFUSED, Null IP, Empty NOERROR) preserving 0x20 query casing.
    /// </summary>
    [ScriptNode(Name = "Block / Static Response", Category = "Responses", Description = "Terminates query with NXDOMAIN, REFUSED, 0.0.0.0, or one/multiple records (A, AAAA, TXT, CNAME, MX, INTERFACE_A/AAAA). Stops execution here by default.")]
    public sealed class DnsResponseGenerator(NetworkInterfaceMonitorService? networkMonitor = null) : DnsScript
    {
        [Property(Name = "Mode", Description = "Response type to synthesize.", ShowOnNode = true, Live = true)]
        public ResponseGenerationMode Mode { get; set; } = ResponseGenerationMode.Records;

        [Property(Name = "Records", Description = "Multiple records: 'A 1.2.3.4 60', 'AAAA ::1 60', 'TXT \"hello\" 60', 'CNAME host 300', 'MX 10 mail 300', 'INTERFACE_A 60', 'INTERFACE_AAAA 60'.")]
        public string[] Records { get; set; } = [];

        [Property(Name = "Default TTL (Seconds)", Description = "Default TTL used when omitted in record entries.")]
        public int DefaultTtl { get; set; } = 60;

        [Property(Name = "Match Question Type", Description = "Only include records matching the queried RecordType (or ANY).")]
        public bool MatchQuestionType { get; set; } = true;

        [Property(Name = "Continue To Next", Description = "If enabled, invokes Next after generating Response.")]
        public bool ContinueToNext { get; set; } = false;

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var question = dnsContext.Request?.Questions.FirstOrDefault();
            var qName = question?.Name ?? DomainName.Root;
            var qType = question?.RecordType ?? RecordType.A;

            switch (Mode)
            {
                case ResponseGenerationMode.NxDomain:
                    dnsContext.ResolutionSource ??= "Blocked";
                    dnsContext.Response = dnsContext.CreateResponse(ReturnCode.NxDomain);
                    break;

                case ResponseGenerationMode.Refused:
                    dnsContext.ResolutionSource ??= "Refused";
                    dnsContext.Response = dnsContext.CreateResponse(ReturnCode.Refused);
                    break;

                case ResponseGenerationMode.EmptyNoError:
                    dnsContext.ResolutionSource ??= "Static";
                    dnsContext.Response = dnsContext.CreateResponse(ReturnCode.NoError);
                    break;

                case ResponseGenerationMode.NullIp:
                {
                    dnsContext.ResolutionSource ??= "Blocked";
                    var response = dnsContext.CreateResponse(ReturnCode.NoError);
                    var ttl = Math.Max(0, DefaultTtl);
                    if (qType == RecordType.A)
                    {
                        response.AnswerRecords.Add(new ARecord(qName, ttl, IPAddress.Any));
                    }
                    else if (qType == RecordType.Aaaa)
                    {
                        response.AnswerRecords.Add(new AaaaRecord(qName, ttl, IPAddress.IPv6None));
                    }
                    dnsContext.ResolutionSource ??= "Static";
                    dnsContext.Response = response;
                    break;
                }

                case ResponseGenerationMode.Records:
                default:
                {
                    var response = dnsContext.CreateResponse(ReturnCode.NoError);
                    var selectors = GetPlugins<DnsInterfaceIpSelector>();

                    IEnumerable<IPAddress> ResolveInterfaceIps(RecordType type)
                    {
                        if (selectors.Count > 0)
                        {
                            return selectors.SelectMany(s => s.GetAddresses(type)).Distinct();
                        }

                        if (networkMonitor is null)
                        {
                            return [];
                        }

                        return NetworkAddressClassifier.GetPublicIpAddresses(networkMonitor)
                            .Select(raw => IPAddress.TryParse(raw, out var ip) ? ip : null)
                            .OfType<IPAddress>()
                            .Where(ip => type == RecordType.Aaaa
                                ? ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                                : ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                    }

                    foreach (var spec in Records ?? [])
                    {
                        var built = DnsRecordHelper.BuildRecordsFromSpec(qName, spec, DefaultTtl, ResolveInterfaceIps);
                        foreach (var record in built)
                        {
                            if (!MatchQuestionType
                                || qType == RecordType.Any
                                || record.RecordType == qType
                                || record.RecordType == RecordType.CName)
                            {
                                response.AnswerRecords.Add(record);
                            }
                        }
                    }

                    dnsContext.ResolutionSource ??= "Static";
                    dnsContext.Response = response;
                    break;
                }
            }

            if (ContinueToNext && Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
