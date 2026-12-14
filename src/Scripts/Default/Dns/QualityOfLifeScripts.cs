using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    public class QualityOfLifeScripts : DnsScript
    {
        public override ValueTask Init()
        {
            return ValueTask.CompletedTask;
        }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            // Fight DNS amplification
            var question = dnsContext.Request.Questions.FirstOrDefault();
            if (question is not null
                && dnsContext.TransportProtocol == TransportProtocol.Udp
                && (question.RecordType == RecordType.Any || question.RecordType == RecordType.Txt || question.RecordType == RecordType.DnsKey)
                && dnsContext.Request.IsDnsSecOk)
            {
                dnsContext.TcpUpgrade();
                return;
            }

            if (Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
