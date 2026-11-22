using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Interfaces;
using System.Net;

namespace Mendako.Scripts.Default.Dns
{
    public class DnsSimpleUpstream(ILogger<DnsSimpleUpstream> logger) : IDnsScript
    {
        private DnsClient upstream;
        public ValueTask Init()
        {
            upstream = new DnsClient(IPAddress.Parse("1.1.1.1"), 50000);
            return ValueTask.CompletedTask;
        }

        public async ValueTask Process(DnsContext dnsContext)
        {
            var questions = dnsContext.Request.Questions.Select(a=>a.Name).ToList();
            logger.LogInformation("Request questions: {0}", questions);

            var resp = await upstream.SendMessageAsync(dnsContext.Request).ConfigureAwait(false);

            dnsContext.Response = resp;
        }

    }
}
