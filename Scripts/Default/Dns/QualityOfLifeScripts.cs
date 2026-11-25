using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    public class QualityOfLifeScripts : IDnsScript
    {
        public async ValueTask Init()
        {
        }

        public async ValueTask Process(DnsContext dnsContext)
        {
            //fight dns-amplication
            var question = dnsContext.Request.Questions.First();
            if (dnsContext.TransportProtocol == TransportProtocol.Udp
                && (question.RecordType == RecordType.Any|| question.RecordType == RecordType.Txt || question.RecordType == RecordType.DnsKey)
                && dnsContext.Request.IsDnsSecOk )
            {
                dnsContext.TcpUpgrade();
            }

            
        }
    }
}
