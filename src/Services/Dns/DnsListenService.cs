using System.Globalization;
using System.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Repositories;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;

namespace Mendako.Services
{
    public class DnsListenService(
        IServiceProvider serviceProvider,
        GraphManager<DnsScript> graphManager,
        ILogger<DnsListenService> logger) : IHostedService
    {
        private readonly SemaphoreSlim _reloadLock = new(1, 1);
        private DnsServer? _dnsServer;
        private volatile bool _queryLoggingEnabled = true;
        private volatile bool _dohEnabled = true;

        public bool IsDohEnabled => _dohEnabled;
        public bool IsQueryLoggingEnabled => _queryLoggingEnabled;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return ReloadConfigurationAsync(cancellationToken);
        }

        public async Task ReloadConfigurationAsync(CancellationToken cancellationToken = default)
        {
            await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (plainEnabled, listenIp, port, dohEnabled, queryLogging) =
                    await ReadConfigAsync(cancellationToken).ConfigureAwait(false);

                _dohEnabled = dohEnabled;
                _queryLoggingEnabled = queryLogging;

                if (_dnsServer is not null)
                {
                    _dnsServer.QueryReceived -= NewQuery;
                    _dnsServer.Stop();
                    _dnsServer = null;
                }

                if (!plainEnabled)
                {
                    logger.LogInformation("Plain DNS listener (UDP/TCP) is disabled in settings.");
                    return;
                }

                var plainEndPoint = new IPEndPoint(listenIp, port);
                var transports = new IServerTransport[]
                {
                    new UdpServerTransport(plainEndPoint),
                    new TcpServerTransport(plainEndPoint),
                };

                var server = new DnsServer(transports);
                server.QueryReceived += NewQuery;
                server.Start();
                _dnsServer = server;

                logger.LogInformation("DNS plain server listening on {Endpoint} (UDP, TCP).", plainEndPoint);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Failed to start/reload plain DNS server.");
                throw;
            }
            finally
            {
                _reloadLock.Release();
            }
        }

        private async Task<(bool PlainEnabled, IPAddress ListenIp, int Port, bool DohEnabled, bool QueryLogging)>
            ReadConfigAsync(CancellationToken cancellationToken)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();

            var plainRaw = await settings.Read("dns_plain_enabled").ConfigureAwait(false);
            bool plainEnabled;
            if (!string.IsNullOrWhiteSpace(plainRaw))
            {
                plainEnabled = !string.Equals(plainRaw, "false", StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                var udpRaw = await settings.Read("dns_udp_enabled").ConfigureAwait(false);
                var tcpRaw = await settings.Read("dns_tcp_enabled").ConfigureAwait(false);
                var udpOn = !string.Equals(udpRaw, "false", StringComparison.OrdinalIgnoreCase);
                var tcpOn = !string.Equals(tcpRaw, "false", StringComparison.OrdinalIgnoreCase);
                plainEnabled = udpOn || tcpOn;
            }

            var addrRaw = await settings.Read("dns_listen_address").ConfigureAwait(false);
            var listenIp = IPAddress.TryParse(addrRaw?.Trim(), out var parsedIp) ? parsedIp : IPAddress.Any;

            var portRaw = await settings.Read("dns_port").ConfigureAwait(false);
            var port = int.TryParse(portRaw, CultureInfo.InvariantCulture, out var parsedPort)
                && parsedPort is >= 1 and <= 65535
                ? parsedPort
                : 53;

            var dohRaw = await settings.Read("doh_enabled").ConfigureAwait(false);
            var dohEnabled = !string.Equals(dohRaw, "false", StringComparison.OrdinalIgnoreCase);

            var logRaw = await settings.Read("dns_query_logging").ConfigureAwait(false);
            var queryLogging = !string.Equals(logRaw, "false", StringComparison.OrdinalIgnoreCase);

            return (plainEnabled, listenIp, port, dohEnabled, queryLogging);
        }

        private async Task NewQuery(object sender, QueryReceivedEventArgs eventArgs)
        {
            try
            {
                DnsContext dnsContext = new DnsContext(eventArgs);
                if (_queryLoggingEnabled)
                {
                    var question = dnsContext.Request?.Questions.FirstOrDefault();
                    logger.LogInformation(
                        "DNS query ({Protocol}) from {Remote}: {Question}",
                        eventArgs.TransportProtocol,
                        eventArgs.RemoteEndpoint,
                        question?.Name.ToString() ?? "<none>");
                }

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

            // curl requires 0 in transaction id because DoH already matches requests and responses
            query.Response!.TransactionID = 0;

            return query.Response;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _dnsServer?.Stop();
            return Task.CompletedTask;
        }
    }
}
