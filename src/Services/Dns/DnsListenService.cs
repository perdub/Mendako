using System.Collections.Concurrent;
using System.Diagnostics;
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
        CertificateService? certificateService = null,
        IConfiguration? configuration = null,
        DnsQueryLogStore? queryLogStore = null) : IHostedService
    {
        private const int DefaultDoqPort = 853;

        private readonly SemaphoreSlim _reloadLock = new(1, 1);
        private readonly ConcurrentDictionary<(TransportProtocol Protocol, string EndpointKey), SniCacheEntry> _connectionSni = new();
        private DnsServer? _dnsServer;
        private volatile bool _plainEnabled = true;
        private volatile bool _dotEnabled = true;
        private volatile bool _doqEnabled = true;
        private volatile bool _queryLoggingEnabled = true;
        private volatile bool _consoleQueryLoggingEnabled = false;
        private volatile bool _dohEnabled = true;
        private long _totalQueries;
        private long _blockedQueries;

        public bool IsPlainEnabled => _plainEnabled;
        public bool IsDotEnabled => _dotEnabled;
        public bool IsDoqEnabled => _doqEnabled;
        public bool IsDohEnabled => _dohEnabled;
        public bool IsQueryLoggingEnabled => _queryLoggingEnabled;
        public bool IsConsoleQueryLoggingEnabled => _consoleQueryLoggingEnabled;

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
                _consoleQueryLoggingEnabled = config.ConsoleQueryLogging;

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
                    transports.Add(new SniAwareTlsServerTransport(
                        dotEndPoint,
                        CreateDnsSslOptions(certificateService, TransportProtocol.Tls),
                        RecordConnectionSni,
                        RemoveConnectionSni));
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
            transports.Add(new QuicServerTransport(doqEndPoint, CreateDnsSslOptions(certificateService, TransportProtocol.Quic)));
            activeListeners.Add($"DoQ {doqEndPoint} (QUIC)");
        }

        private SslServerAuthenticationOptions CreateDnsSslOptions(
            CertificateService certService,
            TransportProtocol protocol)
        {
            return new SslServerAuthenticationOptions
            {
                ServerCertificateSelectionCallback = (sender, hostName) =>
                {
                    if (!string.IsNullOrWhiteSpace(hostName) && sender is QuicConnection quicConnection)
                    {
                        RecordConnectionSni(protocol, quicConnection.RemoteEndPoint, hostName);
                    }

                    return certService.SelectCertificate(null, hostName)!;
                },
            };
        }

        private void RecordConnectionSni(TransportProtocol protocol, IPEndPoint remoteEndPoint, string? hostName)
        {
            if (string.IsNullOrWhiteSpace(hostName))
            {
                return;
            }

            if (_connectionSni.Count > 10_000)
            {
                var cutoff = Environment.TickCount64 - 600_000;
                foreach (var kvp in _connectionSni)
                {
                    if (kvp.Value.LastTickMs < cutoff)
                    {
                        _connectionSni.TryRemove(kvp.Key, out _);
                    }
                }
            }

            var key = (protocol, FormatEndpointKey(remoteEndPoint));
            _connectionSni[key] = new SniCacheEntry(hostName.Trim(), Environment.TickCount64);
        }

        private void RemoveConnectionSni(TransportProtocol protocol, IPEndPoint remoteEndPoint)
        {
            _connectionSni.TryRemove((protocol, FormatEndpointKey(remoteEndPoint)), out _);
        }

        private string? LookupConnectionSni(TransportProtocol protocol, IPEndPoint? remoteEndPoint)
        {
            if (remoteEndPoint is null)
            {
                return null;
            }

            var key = (protocol, FormatEndpointKey(remoteEndPoint));
            return _connectionSni.TryGetValue(key, out var entry) ? entry.Sni : null;
        }

        private static string FormatEndpointKey(IPEndPoint endPoint)
        {
            var ip = endPoint.Address.IsIPv4MappedToIPv6
                ? endPoint.Address.MapToIPv4()
                : endPoint.Address;
            return $"{ip}:{endPoint.Port}";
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
                    if (!string.IsNullOrWhiteSpace(udpRaw) || !string.IsNullOrWhiteSpace(tcpRaw))
                    {
                        plainEnabled = ParseBool(udpRaw) || ParseBool(tcpRaw);
                    }
                    else
                    {
                        plainEnabled = ParseBool(configuration?["Dns:PlainEnabled"]);
                    }
                }

                var addrRaw = await settings.Read("dns_listen_address").ConfigureAwait(false)
                    ?? configuration?["Dns:ListenAddress"];
                var listenIp = IPAddress.TryParse(addrRaw?.Trim(), out var parsedIp) ? parsedIp : IPAddress.Any;

                var plainPort = ParsePort(
                    await settings.Read("dns_port").ConfigureAwait(false) ?? configuration?["Dns:Port"],
                    53);
                var dotEnabled = ParseBool(
                    await settings.Read("dns_dot_enabled").ConfigureAwait(false) ?? configuration?["Dns:DotEnabled"]);
                var dotPort = ParsePort(
                    await settings.Read("dns_dot_port").ConfigureAwait(false) ?? configuration?["Dns:DotPort"],
                    TlsServerTransport.DEFAULT_PORT);
                var doqEnabled = ParseBool(
                    await settings.Read("dns_doq_enabled").ConfigureAwait(false) ?? configuration?["Dns:DoqEnabled"]);
                var doqPort = ParsePort(
                    await settings.Read("dns_doq_port").ConfigureAwait(false) ?? configuration?["Dns:DoqPort"],
                    DefaultDoqPort);
                var dohEnabled = ParseBool(
                    await settings.Read("doh_enabled").ConfigureAwait(false) ?? configuration?["Dns:DohEnabled"]);
                var queryLogging = ParseBool(
                    await settings.Read("dns_query_logging").ConfigureAwait(false) ?? configuration?["Dns:QueryLogging"]);
                var consoleQueryLogging = ParseBool(
                    await settings.Read("dns_console_query_logging").ConfigureAwait(false) ?? configuration?["Dns:ConsoleQueryLogging"],
                    fallback: false);

                return new DnsListenerConfig(
                    plainEnabled,
                    listenIp,
                    plainPort,
                    dotEnabled,
                    dotPort,
                    doqEnabled,
                    doqPort,
                    dohEnabled,
                    queryLogging,
                    consoleQueryLogging);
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
            _connectionSni.Clear();
        }

        private Task OnServerException(object sender, ExceptionEventArgs eventArgs)
        {
            logger.LogDebug(eventArgs.Exception, "DNS transport exception.");
            return Task.CompletedTask;
        }

        private Task NewQuery(object sender, QueryReceivedEventArgs eventArgs)
        {
            var sni = eventArgs.TransportProtocol is TransportProtocol.Tls or TransportProtocol.Quic
                ? LookupConnectionSni(eventArgs.TransportProtocol, eventArgs.RemoteEndpoint)
                : null;
            return ProcessQueryInternalAsync(eventArgs, sni, null, CancellationToken.None);
        }

        private async Task ProcessQueryInternalAsync(
            QueryReceivedEventArgs eventArgs,
            string? requestHost,
            string? requestToken,
            CancellationToken cancellationToken)
        {
            var startTimestamp = _queryLoggingEnabled && queryLogStore is not null
                ? Stopwatch.GetTimestamp()
                : 0;
            DnsContext? dnsContext = null;

            try
            {
                dnsContext = new DnsContext(eventArgs)
                {
                    RequestHost = requestHost,
                    RequestToken = requestToken,
                };
                if (_consoleQueryLoggingEnabled)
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

                if (!dnsContext.SkipCasingRestore)
                {
                    DnsRecordHelper.RestoreQuestionCasing(dnsContext.Request, dnsContext.Response);
                }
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
            finally
            {
                if (startTimestamp != 0 && queryLogStore is not null && dnsContext is not null)
                {
                    RecordQueryLog(queryLogStore, eventArgs, dnsContext, Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
                }
            }
        }

        private static void RecordQueryLog(
            DnsQueryLogStore store,
            QueryReceivedEventArgs eventArgs,
            DnsContext dnsContext,
            double elapsedMs)
        {
            var question = dnsContext.Request?.Questions.FirstOrDefault();
            var domain = question?.Name.ToString().TrimEnd('.') ?? string.Empty;
            if (string.IsNullOrEmpty(domain))
            {
                domain = "<root>";
            }

            var queryType = question?.RecordType.ToString().ToUpperInvariant() ?? "NONE";
            var protocol = eventArgs.TransportProtocol switch
            {
                TransportProtocol.Udp => "UDP",
                TransportProtocol.Tcp => "TCP",
                TransportProtocol.Tls => "DoT",
                TransportProtocol.Quic => "DoQ",
                TransportProtocol.Https => "DoH",
                _ => eventArgs.TransportProtocol.ToString(),
            };

            var response = dnsContext.Response;
            var responseCode = response is null
                ? "DROP"
                : response.IsTruncated
                    ? "TC=1"
                    : response.ReturnCode.ToString();

            var status = dnsContext.Verdict.IsBlocked
                ? "Blocked"
                : !string.IsNullOrWhiteSpace(dnsContext.ResolutionSource)
                    ? dnsContext.ResolutionSource
                    : response is null
                        ? "Dropped"
                        : response.ReturnCode == ReturnCode.ServerFailure
                            ? "Error"
                            : response.ReturnCode == ReturnCode.Refused
                                ? "Refused"
                                : response.ReturnCode == ReturnCode.NxDomain && dnsContext.AppliedRule is not null
                                    ? "Blocked"
                                    : response.AnswerRecords.Count == 0
                                        ? "Empty"
                                        : "Processed";

            var remoteIp = eventArgs.RemoteEndpoint?.Address;
            if (remoteIp is not null && remoteIp.IsIPv4MappedToIPv6)
            {
                remoteIp = remoteIp.MapToIPv4();
            }

            var answers = ExtractAnswers(response);

            store.Add(
                protocol: protocol,
                clientIp: remoteIp?.ToString() ?? "unknown",
                clientName: dnsContext.Client?.Name,
                requestHost: dnsContext.RequestHost,
                domain: domain,
                queryType: queryType,
                responseCode: responseCode,
                status: status,
                rule: dnsContext.AppliedRule,
                elapsedMs: elapsedMs,
                answers: answers);
        }

        private static IReadOnlyList<string> ExtractAnswers(DnsMessage? response)
        {
            if (response is null || response.AnswerRecords.Count == 0)
            {
                return [];
            }

            var count = Math.Min(8, response.AnswerRecords.Count);
            var list = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                var record = response.AnswerRecords[i];
                var formatted = record switch
                {
                    ARSoft.Tools.Net.Dns.ARecord a => $"A {a.Address}",
                    ARSoft.Tools.Net.Dns.AaaaRecord aaaa => $"AAAA {aaaa.Address}",
                    ARSoft.Tools.Net.Dns.CNameRecord cname => $"CNAME {cname.CanonicalName.ToString().TrimEnd('.')}",
                    ARSoft.Tools.Net.Dns.TxtRecord txt => $"TXT {txt.TextData}",
                    ARSoft.Tools.Net.Dns.MxRecord mx => $"MX {mx.Preference} {mx.ExchangeDomainName.ToString().TrimEnd('.')}",
                    ARSoft.Tools.Net.Dns.NsRecord ns => $"NS {ns.NameServer.ToString().TrimEnd('.')}",
                    ARSoft.Tools.Net.Dns.PtrRecord ptr => $"PTR {ptr.PointerDomainName.ToString().TrimEnd('.')}",
                    _ => $"{record.RecordType} (ttl {record.TimeToLive}s)",
                };
                list.Add(formatted);
            }

            if (response.AnswerRecords.Count > count)
            {
                list.Add($"+{response.AnswerRecords.Count - count} more");
            }

            return list;
        }

        public Task<DnsMessageBase?> ProcessMessage(
            DnsMessageBase dnsMessage,
            IPEndPoint remoteClient,
            CancellationToken cancellationToken = default) =>
            ProcessMessage(dnsMessage, remoteClient, null, null, cancellationToken);

        public async Task<DnsMessageBase?> ProcessMessage(
            DnsMessageBase dnsMessage,
            IPEndPoint remoteClient,
            string? requestHost,
            string? requestToken,
            CancellationToken cancellationToken = default)
        {
            QueryReceivedEventArgs query = new QueryReceivedEventArgs(dnsMessage, TransportProtocol.Https, remoteClient);
            await ProcessQueryInternalAsync(query, requestHost, requestToken, cancellationToken).ConfigureAwait(false);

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

        private readonly record struct SniCacheEntry(string Sni, long LastTickMs);

        private readonly record struct DnsListenerConfig(
            bool PlainEnabled,
            IPAddress ListenIp,
            int PlainPort,
            bool DotEnabled,
            int DotPort,
            bool DoqEnabled,
            int DoqPort,
            bool DohEnabled,
            bool QueryLogging,
            bool ConsoleQueryLogging);
    }
}
