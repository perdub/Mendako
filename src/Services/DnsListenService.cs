using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using System.Net;

namespace Mendako.Services
{
    public class DnsListenService(GraphManager<DnsScript> graphManager, ILogger<DnsListenService> logger) : IHostedService
    {
        private DnsServer dnsServer;
        public Task StartAsync(CancellationToken cancellationToken)
        {
            List<IServerTransport> transports = new List<IServerTransport>();

            var plainEndPoint = IPEndPoint.Parse("0.0.0.0:53");
            transports.Add(new UdpServerTransport(plainEndPoint));
            transports.Add(new TcpServerTransport(plainEndPoint));

            dnsServer = new DnsServer(transports.ToArray());

            dnsServer.QueryReceived += NewQuery;
            try
            {
                dnsServer.Start();
                logger.LogInformation("DNS server listening on {Endpoint} (UDP, TCP).", plainEndPoint);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to start DNS server on {Endpoint}.", plainEndPoint);
                throw;
            }

            return Task.CompletedTask;
        }

        private async Task NewQuery(object sender, QueryReceivedEventArgs eventArgs)
        {
            try
            {
                DnsContext dnsContext = new DnsContext(eventArgs);
                var question = dnsContext.Request?.Questions.FirstOrDefault();
                logger.LogInformation(
                    "DNS query ({Protocol}) from {Remote}: {Question}",
                    eventArgs.TransportProtocol,
                    eventArgs.RemoteEndpoint,
                    question?.Name.ToString() ?? "<none>");

                var enter = graphManager.CurrentGraph.Enter;
                if (enter is not null)
                {
                    await enter.Process(dnsContext).ConfigureAwait(false);
                }
                eventArgs.Response = dnsContext.Response;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error processing DNS query from {Remote}.", eventArgs.RemoteEndpoint);
            }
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
