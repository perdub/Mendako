using System.Globalization;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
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
        ILogger<DnsListenService> logger,
        CertificateService? certificateService = null) : IHostedService
    {
        private const int DefaultDoqPort = 853;

        private readonly SemaphoreSlim _reloadLock = new(1, 1);
        private DnsServer? _dnsServer;
        private volatile bool _plainEnabled = true;
        private volatile bool _dotEnabled = true;
        private volatile bool _doqEnabled = true;
        private volatile bool _queryLoggingEnabled = true;
        private volatile bool _dohEnabled = true;
        private long _totalQueries;
        private long _blockedQueries;

        public bool IsPlainEnabled => _plainEnabled;
        public bool IsDotEnabled => _dotEnabled;
        public bool IsDoqEnabled => _doqEnabled;
        public bool IsDohEnabled => _dohEnabled;
        public bool IsQueryLoggingEnabled => _queryLoggingEnabled;

        public (long TotalQueries, long BlockedQueries) GetQueryCounters() =>
            (Volatile.Read(ref _totalQueries), Volatile.Read(ref _blockedQueries));

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return ReloadConfigurationAsync(cancellationToken);
        }

        public async Task ReloadConfigurationAsync(CancellationToken cancellationToken = default)
        {
            await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var config = await ReadConfigAsync(cancellationToken).ConfigureAwait(false);

                _plainEnabled = config.PlainEnabled;
                _dotEnabled = config.DotEnabled;
                _doqEnabled = config.DoqEnabled;
                _dohEnabled = config.DohEnabled;
                _queryLoggingEnabled = config.QueryLogging;

                StopCurrentServer();

                var transports = BuildTransports(config, out var activeListeners);
                if (transports.Count == 0)
                {
                    logger.LogInformation("All DNS socket listeners (UDP/TCP, DoT, DoQ) are disabled or unavailable.");
                    return;
                }

                var server = new DnsServer(transports.ToArray());
                server.QueryReceived += NewQuery;
                server.ExceptionThrown += OnServerException;
                server.Start();
                _dnsServer = server;

                logger.LogInformation("DNS server listening on {Listeners}.", string.Join(", ", activeListeners));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Failed to start/reload DNS server.");
                throw;
            }
            finally
            {
                _reloadLock.Release();
            }
        }

        private List<IServerTransport> BuildTransports(DnsListenerConfig config, out List<string> activeListeners)
        {
            var transports = new List<IServerTransport>();
            activeListeners = [];

            if (config.PlainEnabled)
            {
                var plainEndPoint = new IPEndPoint(config.ListenIp, config.PlainPort);
                transports.Add(new UdpServerTransport(plainEndPoint));
                transports.Add(new TcpServerTransport(plainEndPoint));
                activeListeners.Add($"Plain {plainEndPoint} (UDP, TCP)");
            }

            if (config.DotEnabled)
            {
                if (certificateService is null)
                {
                    logger.LogWarning("DNS-over-TLS (DoT) is enabled in settings, but CertificateService is unavailable.");
                }
                else
                {
                    var dotEndPoint = new IPEndPoint(config.ListenIp, config.DotPort);
                    transports.Add(new TlsServerTransport(dotEndPoint, CreateDnsSslOptions(certificateService)));
                    activeListeners.Add($"DoT {dotEndPoint} (TLS)");
                }
            }

            if (config.DoqEnabled)
            {
                TryAddDoqTransport(config, transports, activeListeners);
            }

            return transports;
        }

        private void TryAddDoqTransport(
            DnsListenerConfig config,
            List<IServerTransport> transports,
            List<string> activeListeners)
        {
            if (certificateService is null)
            {
                logger.LogWarning("DNS-over-QUIC (DoQ) is enabled in settings, but CertificateService is unavailable.");
                return;
            }

            if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                || !QuicListener.IsSupported)
            {
                logger.LogWarning("DNS-over-QUIC (DoQ) is enabled in settings, but QUIC is not supported on this host.");
                return;
            }

            var doqEndPoint = new IPEndPoint(config.ListenIp, config.DoqPort);
            transports.Add(new QuicServerTransport(doqEndPoint, CreateDnsSslOptions(certificateService)));
            activeListeners.Add($"DoQ {doqEndPoint} (QUIC)");
        }

        private static SslServerAuthenticationOptions CreateDnsSslOptions(CertificateService certService)
        {
            return new SslServerAuthenticationOptions
            {
                ServerCertificateSelectionCallback = (_, hostName) => certService.SelectCertificate(null, hostName)!,
            };
        }

        private async Task<DnsListenerConfig> ReadConfigAsync(CancellationToken cancellationToken)
        {
            var scope = serviceProvider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();

                var plainRaw = await settings.Read("dns_plain_enabled").ConfigureAwait(false);
                bool plainEnabled;
                if (!string.IsNullOrWhiteSpace(plainRaw))
                {
                    plainEnabled = ParseBool(plainRaw);
                }
                else
                {
                    var udpRaw = await settings.Read("dns_udp_enabled").ConfigureAwait(false);
                    var tcpRaw = await settings.Read("dns_tcp_enabled").ConfigureAwait(false);
                    plainEnabled = ParseBool(udpRaw) || ParseBool(tcpRaw);
                }

                var addrRaw = await settings.Read("dns_listen_address").ConfigureAwait(false);
                var listenIp = IPAddress.TryParse(addrRaw?.Trim(), out var parsedIp) ? parsedIp : IPAddress.Any;

                var plainPort = ParsePort(await settings.Read("dns_port").ConfigureAwait(false), 53);
                var dotEnabled = ParseBool(await settings.Read("dns_dot_enabled").ConfigureAwait(false));
                var dotPort = ParsePort(await settings.Read("dns_dot_port").ConfigureAwait(false), TlsServerTransport.DEFAULT_PORT);
                var doqEnabled = ParseBool(await settings.Read("dns_doq_enabled").ConfigureAwait(false));
                var doqPort = ParsePort(await settings.Read("dns_doq_port").ConfigureAwait(false), DefaultDoqPort);
                var dohEnabled = ParseBool(await settings.Read("doh_enabled").ConfigureAwait(false));
                var queryLogging = ParseBool(await settings.Read("dns_query_logging").ConfigureAwait(false));

                return new DnsListenerConfig(
                    plainEnabled,
                    listenIp,
                    plainPort,
                    dotEnabled,
                    dotPort,
                    doqEnabled,
                    doqPort,
                    dohEnabled,
                    queryLogging);
            }
        }

        private static bool ParseBool(string? raw, bool fallback = true)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return fallback;
            }

            return !string.Equals(raw.Trim(), "false", StringComparison.OrdinalIgnoreCase);
        }

        private static int ParsePort(string? raw, int fallback)
        {
            return int.TryParse(raw, CultureInfo.InvariantCulture, out var parsed)
                && parsed is >= 1 and <= 65535
                ? parsed
                : fallback;
        }

        private void StopCurrentServer()
        {
            if (_dnsServer is null)
            {
                return;
            }

            _dnsServer.QueryReceived -= NewQuery;
            _dnsServer.ExceptionThrown -= OnServerException;
            _dnsServer.Stop();
            _dnsServer = null;
        }

        private Task OnServerException(object sender, ExceptionEventArgs eventArgs)
        {
            logger.LogDebug(eventArgs.Exception, "DNS transport exception.");
            return Task.CompletedTask;
        }

        private Task NewQuery(object sender, QueryReceivedEventArgs eventArgs)
        {
            return ProcessQueryInternalAsync(eventArgs, CancellationToken.None);
        }

        private async Task ProcessQueryInternalAsync(QueryReceivedEventArgs eventArgs, CancellationToken cancellationToken)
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
                    await enter.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }

                Interlocked.Increment(ref _totalQueries);
                if (dnsContext.Verdict.IsBlocked)
                {
                    Interlocked.Increment(ref _blockedQueries);
                }

                DnsRecordHelper.RestoreQuestionCasing(dnsContext.Request, dnsContext.Response);
                eventArgs.Response = dnsContext.Response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug("DNS query from {Remote} cancelled.", eventArgs.RemoteEndpoint);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error processing DNS query from {Remote}.", eventArgs.RemoteEndpoint);
            }
        }

        public async Task<DnsMessageBase?> ProcessMessage(
            DnsMessageBase dnsMessage,
            IPEndPoint remoteClient,
            CancellationToken cancellationToken = default)
        {
            QueryReceivedEventArgs query = new QueryReceivedEventArgs(dnsMessage, TransportProtocol.Https, remoteClient);
            await ProcessQueryInternalAsync(query, cancellationToken).ConfigureAwait(false);

            // curl requires 0 in transaction id because DoH already matches requests and responses
            if (query.Response is not null)
            {
                query.Response.TransactionID = 0;
            }

            return query.Response;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopCurrentServer();
            return Task.CompletedTask;
        }

        private readonly record struct DnsListenerConfig(
            bool PlainEnabled,
            IPAddress ListenIp,
            int PlainPort,
            bool DotEnabled,
            int DotPort,
            bool DoqEnabled,
            int DoqPort,
            bool DohEnabled,
            bool QueryLogging);
    }
}
