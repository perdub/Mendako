using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using System.Net;

namespace Mendako.Scripts.Default.Dns
{
    [ScriptNode(Name = "Simple Upstream (1 IP)", Category = "Resolvers", Description = "Forwards DNS queries to a single UDP/TCP upstream IP address.")]
    public class DnsSimpleUpstream(ILogger<DnsSimpleUpstream> logger) : DnsScript
    {
        private DnsClient? upstream;

        [Property(Name = "Upstream IP", Description = "Upstream DNS resolver IP address")]
        public string UpstreamIp { get; set; } = "1.1.1.1";

        [Property(Name = "Timeout (ms)", Description = "Upstream request timeout in milliseconds")]
        public int TimeoutMs { get; set; } = 5000;

        public override ValueTask Init()
        {
            upstream = new DnsClient(IPAddress.Parse(UpstreamIp), TimeoutMs);
            return ValueTask.CompletedTask;
        }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            if (upstream is null)
            {
                await Init().ConfigureAwait(false);
            }

            var questions = dnsContext.Request.Questions.Select(a => a.Name).ToList();
            logger.LogInformation("Request questions: {Questions}", questions);

            var resp = await upstream!.SendMessageAsync(dnsContext.Request, cancellationToken).ConfigureAwait(false);
            dnsContext.Response = resp;

            if (Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
