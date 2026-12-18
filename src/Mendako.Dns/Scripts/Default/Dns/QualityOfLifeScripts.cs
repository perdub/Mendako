using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    [ScriptNode(Name = "Anti-Amplification (Force TCP)", Category = "Security", Description = "Resolves via Next and upgrades UDP responses exceeding Max UDP Response Bytes (default 100 B) to TCP (TC=1).")]
    public class QualityOfLifeScripts : DnsScript
    {
        [Property(Name = "Max UDP Response Bytes", Description = "Maximum outgoing UDP DNS response size in bytes before forcing TCP fallback (TC=1).")]
        public int MaxUdpResponseBytes { get; set; } = 100;

        [Property(Name = "Force TCP On ANY / DNSKEY (DO=1)", Description = "Immediately upgrade UDP ANY or DNSSEC DNSKEY queries to TCP before calling Next.", ShowOnNode = true, Live = true)]
        public bool ForceTcpOnAnyOrDnsKey { get; set; } = true;

        public override ValueTask Init()
        {
            return ValueTask.CompletedTask;
        }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var question = dnsContext.Request?.Questions.FirstOrDefault();
            var isUdp = dnsContext.TransportProtocol == TransportProtocol.Udp;

            if (isUdp
                && ForceTcpOnAnyOrDnsKey
                && question is not null
                && (question.RecordType == RecordType.Any
                    || (question.RecordType == RecordType.DnsKey && dnsContext.Request!.IsDnsSecOk)))
            {
                dnsContext.TcpUpgrade();
                return;
            }

            if (Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }

            if (!isUdp || dnsContext.Response is null || dnsContext.Response.IsTruncated)
            {
                return;
            }

            var limitBytes = Math.Max(12, MaxUdpResponseBytes);
            var estimatedBytes = DnsRecordHelper.EstimateMessageBytes(dnsContext.Response);
            if (estimatedBytes > limitBytes)
            {
                dnsContext.TcpUpgrade();
            }
        }
    }
}
