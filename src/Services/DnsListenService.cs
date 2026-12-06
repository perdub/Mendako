using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using System.Net;

namespace Mendako.Services
{
    public class DnsListenService(DnsRequestPipeline requestPipeline) : IHostedService
    {
        private DnsServer dnsServer;
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            List<IServerTransport> transports = new List<IServerTransport>();

            var plainEndPoint = IPEndPoint.Parse("0.0.0.0:53");
            transports.Add(new UdpServerTransport(plainEndPoint));
            transports.Add(new TcpServerTransport(plainEndPoint));

            dnsServer = new DnsServer(transports.ToArray());

            dnsServer.QueryReceived += NewQuery;
            dnsServer.Start();
        }

        private async Task NewQuery(object sender, QueryReceivedEventArgs eventArgs)
        {
            DnsContext dnsContext = new DnsContext(eventArgs);
            if (requestPipeline.PipelineEnter is not null)
            {
                await requestPipeline.PipelineEnter.Process(dnsContext);
            }
            eventArgs.Response = dnsContext.Response;
        }

        public async Task<DnsMessageBase?> ProcessMessage(DnsMessageBase dnsMessage, IPEndPoint remoteClient)
        {
            QueryReceivedEventArgs query = new QueryReceivedEventArgs(dnsMessage, TransportProtocol.Https, remoteClient);
            await NewQuery(this, query).ConfigureAwait(false);
            
            //curl required 0 in transaction id because doh already match requests and responces
            query.Response!.TransactionID = 0;

            return query.Response;
        }


        public async Task StopAsync(CancellationToken cancellationToken)
        {
            dnsServer.Stop();
        }
    }
}
