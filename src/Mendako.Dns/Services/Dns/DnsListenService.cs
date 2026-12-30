using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Runtime.InteropServices;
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
        DnsQueryLogStore? queryLogStore = null,
        RuntimeMetricsState? metricsState = null) : IHostedService
    {
        private const int DefaultDoqPort = 853;
        private const int MaxPooledContexts = 2048;
        private const int CounterSlotCount = 64;

        [ThreadStatic]
        private static DnsContext? t_cachedContext;

        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct QueryCounterSlot
        {
            [FieldOffset(0)]
            public long Total;

            [FieldOffset(8)]
            public long Blocked;
        }

        private readonly SemaphoreSlim _reloadLock = new(1, 1);
        private readonly ConcurrentDictionary<(TransportProtocol Protocol, IPAddress Address, int Port), SniCacheEntry> _connectionSni = new();
        private readonly ConcurrentQueue<DnsContext> _contextPool = new();
        private readonly QueryCounterSlot[] _counterSlots = new QueryCounterSlot[CounterSlotCount];
        private int _contextPoolCount;
        private DnsServer? _dnsServer;
        private volatile bool _plainEnabled = true;
        private volatile bool _dotEnabled = true;
        private volatile bool _doqEnabled = true;
        private volatile bool _queryLoggingEnabled = true;
        private volatile bool _consoleQueryLoggingEnabled = false;
        private volatile bool _dohEnabled = true;
        private volatile bool _allowPreEncoded = false;
        private Action<DnsContext, QueryReceivedEventArgs, long>? _finalizeAction;

        public bool IsPlainEnabled => _plainEnabled;
        public bool IsDotEnabled => _dotEnabled;
        public bool IsDoqEnabled => _doqEnabled;
        public bool IsDohEnabled => _dohEnabled;
        public bool IsQueryLoggingEnabled => _queryLoggingEnabled;
        public bool IsConsoleQueryLoggingEnabled => _consoleQueryLoggingEnabled;

        public (long TotalQueries, long BlockedQueries) GetQueryCounters()
        {
            long total = 0;
            long blocked = 0;
            var slots = _counterSlots;
            for (var i = 0; i < slots.Length; i++)
            {
                total += Volatile.Read(ref slots[i].Total);
                blocked += Volatile.Read(ref slots[i].Blocked);
            }
            return (total, blocked);
        }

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

                var previous = _applied;
                if (previous is null || previous.Value with
                    {
                        DohEnabled = config.DohEnabled,
                        QueryLogging = config.QueryLogging,
                        ConsoleQueryLogging = config.ConsoleQueryLogging,
                    } != config)
                {
                    StopCurrentServer();
                    try
                    {
                        StartListeners(config);
                    }
                    catch (Exception failure) when (previous.HasValue)
                    {
                        try
                        {
                            StartListeners(previous.Value);
                            logger.LogWarning("Restored previous DNS listeners after reload failure.");
                        }
                        catch (Exception rollback)
                        {
                            _applied = null;
                            _plainEnabled = _dotEnabled = _doqEnabled = false;
                            throw new AggregateException(failure, rollback);
                        }
                        throw;
                    }
                }
                _applied = config;
                _plainEnabled = config.PlainEnabled;
                _dotEnabled = config.DotEnabled;
                _doqEnabled = config.DoqEnabled;
                _dohEnabled = config.DohEnabled;
                _queryLoggingEnabled = config.QueryLogging;
                _consoleQueryLoggingEnabled = config.ConsoleQueryLogging;
                var loggingActive = config.QueryLogging && queryLogStore is not null;
                _allowPreEncoded = !loggingActive;
                Volatile.Write(
                    ref _finalizeAction,
                    loggingActive ? FinalizeWithLogging : FinalizeFast);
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

        private DnsListenerConfig? _applied;

        private void StartListeners(DnsListenerConfig config)
        {
            var transports = BuildTransports(config, out var activeListeners);
            if (transports.Count == 0)
            {
                logger.LogInformation("All DNS socket listeners (UDP/TCP, DoT, DoQ) are disabled or unavailable.");
                return;
            }

            var server = new DnsServer(transports.ToArray())
            {
                EnableQueryPooling = true,
            };
            server.QueryReceived += NewQuery;
            server.ExceptionThrown += OnServerException;
            try
            {
                server.Start();
            }
            catch
            {
                try { server.Stop(); }
                catch (Exception cleanup) { logger.LogError(cleanup, "DNS listener cleanup failed."); }
                throw;
            }
            _dnsServer = server;

            logger.LogInformation("DNS server listening on {Listeners}.", string.Join(", ", activeListeners));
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
                        certificateService.SelectCertificateContext,
                        RecordConnectionSni,
                        RemoveConnectionSni, logger));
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
                    if (kvp.Key.Protocol == TransportProtocol.Quic && kvp.Value.LastTickMs < cutoff)
                    {
                        _connectionSni.TryRemove(kvp);
                    }
                }
            }

            var key = BuildEndpointKey(protocol, remoteEndPoint);
            _connectionSni[key] = new SniCacheEntry(hostName.Trim(), Environment.TickCount64);
        }

        private void RemoveConnectionSni(TransportProtocol protocol, IPEndPoint remoteEndPoint)
        {
            _connectionSni.TryRemove(BuildEndpointKey(protocol, remoteEndPoint), out _);
        }

        private string? LookupConnectionSni(TransportProtocol protocol, IPEndPoint? remoteEndPoint)
        {
            if (remoteEndPoint is null)
            {
                return null;
            }

            var key = BuildEndpointKey(protocol, remoteEndPoint);
            if (!_connectionSni.TryGetValue(key, out var entry))
            {
                return null;
            }

            var now = Environment.TickCount64;
            if (protocol == TransportProtocol.Quic && now - entry.LastTickMs >= 60_000)
            {
                _connectionSni.TryUpdate(key, entry with { LastTickMs = now }, entry);
            }
            return entry.Sni;
        }

        private static (TransportProtocol Protocol, IPAddress Address, int Port) BuildEndpointKey(
            TransportProtocol protocol,
            IPEndPoint endPoint)
        {
            var ip = endPoint.Address.IsIPv4MappedToIPv6
                ? endPoint.Address.MapToIPv4()
                : endPoint.Address;
            return (protocol, ip, endPoint.Port);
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
                var listenIp = IPAddress.TryParse(addrRaw?.Trim(), out var parsedIp) ? parsedIp : IPAddress.IPv6Any;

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

        private DnsContext RentContext(
            QueryReceivedEventArgs eventArgs,
            string? requestHost,
            string? requestToken,
            bool allowPreEncoded,
            IPEndPoint? remoteEndpointOverride = null)
        {
            var ctx = t_cachedContext;
            if (ctx is not null)
            {
                t_cachedContext = null;
                ctx.Reset(eventArgs, requestHost, requestToken, allowPreEncoded, remoteEndpointOverride);
                return ctx;
            }

            if (_contextPool.TryDequeue(out ctx))
            {
                Interlocked.Decrement(ref _contextPoolCount);
                ctx.Reset(eventArgs, requestHost, requestToken, allowPreEncoded, remoteEndpointOverride);
                return ctx;
            }

            ctx = new DnsContext(eventArgs, allowPreEncoded, remoteEndpointOverride)
            {
                RequestHost = requestHost,
                RequestToken = requestToken,
            };
            return ctx;
        }

        private void ReturnContext(DnsContext? ctx)
        {
            if (ctx is null)
            {
                return;
            }

            ctx.Clear();
            if (t_cachedContext is null)
            {
                t_cachedContext = ctx;
                return;
            }

            if (Volatile.Read(ref _contextPoolCount) >= MaxPooledContexts)
            {
                return;
            }

            Interlocked.Increment(ref _contextPoolCount);
            _contextPool.Enqueue(ctx);
        }

        private Task ProcessQueryInternalAsync(
            QueryReceivedEventArgs eventArgs,
            string? requestHost,
            string? requestToken,
            CancellationToken cancellationToken,
            IPEndPoint? remoteEndpointOverride = null)
        {
            var allowPreEncoded = _allowPreEncoded;
            var startTimestamp = allowPreEncoded
                ? 0
                : Stopwatch.GetTimestamp();
            var dnsContext = RentContext(eventArgs, requestHost, requestToken, allowPreEncoded, remoteEndpointOverride);

            try
            {
                if (_consoleQueryLoggingEnabled)
                {
                    var question = dnsContext.Request?.Questions is { Count: > 0 } qs ? qs[0] : null;
                    logger.LogInformation(
                        "DNS query ({Protocol}) from {Remote}: {Question}",
                        eventArgs.TransportProtocol,
                        eventArgs.RemoteEndpoint,
                        question?.Name.ToString() ?? "<none>");
                }

                var enter = graphManager.CurrentGraph.Enter;
                if (enter is not null)
                {
                    var processTask = enter.Process(dnsContext, cancellationToken);
                    if (!processTask.IsCompletedSuccessfully)
                    {
                        return CompleteQuerySlowAsync(processTask, dnsContext, eventArgs, startTimestamp, cancellationToken);
                    }
                    processTask.GetAwaiter().GetResult();
                }

                FinalizeQuery(dnsContext, eventArgs, startTimestamp);
                ReturnContext(dnsContext);
                return Task.CompletedTask;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug("DNS query from {Remote} cancelled.", eventArgs.RemoteEndpoint);
                FinalizeQueryLogOnly(dnsContext, eventArgs, startTimestamp);
                ReturnContext(dnsContext);
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error processing DNS query from {Remote}.", eventArgs.RemoteEndpoint);
                FinalizeQueryLogOnly(dnsContext, eventArgs, startTimestamp);
                ReturnContext(dnsContext);
                return Task.CompletedTask;
            }
        }

        private async Task CompleteQuerySlowAsync(
            ValueTask processTask,
            DnsContext dnsContext,
            QueryReceivedEventArgs eventArgs,
            long startTimestamp,
            CancellationToken cancellationToken)
        {
            try
            {
                await processTask.ConfigureAwait(false);
                FinalizeQuery(dnsContext, eventArgs, startTimestamp);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug("DNS query from {Remote} cancelled.", eventArgs.RemoteEndpoint);
                FinalizeQueryLogOnly(dnsContext, eventArgs, startTimestamp);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error processing DNS query from {Remote}.", eventArgs.RemoteEndpoint);
                FinalizeQueryLogOnly(dnsContext, eventArgs, startTimestamp);
            }
            finally
            {
                ReturnContext(dnsContext);
            }
        }

        private void FinalizeQuery(DnsContext dnsContext, QueryReceivedEventArgs eventArgs, long startTimestamp)
        {
            var action = Volatile.Read(ref _finalizeAction) ?? (_allowPreEncoded ? FinalizeFast : FinalizeWithLogging);
            action(dnsContext, eventArgs, startTimestamp);
        }

        private void FinalizeFast(DnsContext dnsContext, QueryReceivedEventArgs eventArgs, long startTimestamp)
        {
            RecordQueryMetrics(dnsContext);
            dnsContext.CommitResponse(eventArgs);
        }

        private void FinalizeWithLogging(DnsContext dnsContext, QueryReceivedEventArgs eventArgs, long startTimestamp)
        {
            RecordQueryMetrics(dnsContext);
            dnsContext.CommitResponse(eventArgs);
            FinalizeQueryLogOnly(dnsContext, eventArgs, startTimestamp);
        }

        private void RecordQueryMetrics(DnsContext dnsContext)
        {
            if (metricsState?.IsEnabled ?? true)
            {
                ref var slot = ref _counterSlots[Thread.GetCurrentProcessorId() & (CounterSlotCount - 1)];
                Interlocked.Increment(ref slot.Total);
                if (dnsContext.Verdict.IsBlocked)
                {
                    Interlocked.Increment(ref slot.Blocked);
                }
            }
        }

        private void FinalizeQueryLogOnly(DnsContext dnsContext, QueryReceivedEventArgs eventArgs, long startTimestamp)
        {
            if (startTimestamp != 0 && queryLogStore is not null)
            {
                RecordQueryLog(queryLogStore, eventArgs, dnsContext, Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
            }
        }

        private static void RecordQueryLog(
            DnsQueryLogStore store,
            QueryReceivedEventArgs eventArgs,
            DnsContext dnsContext,
            double elapsedMs)
        {
            var question = dnsContext.Request?.Questions.FirstOrDefault();
            var response = dnsContext.Response;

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

            ARSoft.Tools.Net.Dns.DnsRecordBase[]? rawAnswers = null;
            if (response is not null && response.AnswerRecords.Count > 0)
            {
                var count = response.AnswerRecords.Count;
                rawAnswers = new ARSoft.Tools.Net.Dns.DnsRecordBase[count];
                for (var i = 0; i < count; i++)
                {
                    rawAnswers[i] = response.AnswerRecords[i];
                }
            }

            store.Add(
                protocol: eventArgs.TransportProtocol,
                clientIp: remoteIp,
                clientName: dnsContext.Client?.Name,
                requestHost: dnsContext.RequestHost,
                questionName: question?.Name,
                queryType: question?.RecordType,
                responseCode: response?.ReturnCode,
                isTruncated: response?.IsTruncated ?? false,
                status: status,
                rule: dnsContext.AppliedRule,
                elapsedMs: elapsedMs,
                answers: rawAnswers);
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

        internal Task ProcessDohQueryAsync(
            QueryReceivedEventArgs query,
            IPEndPoint? remoteClientOverride,
            string? requestHost,
            string? requestToken,
            CancellationToken cancellationToken = default)
        {
            var task = ProcessQueryInternalAsync(query, requestHost, requestToken, cancellationToken, remoteClientOverride);
            if (!task.IsCompletedSuccessfully)
            {
                return CompleteDohQuerySlowAsync(task, query);
            }

            if (query.Response is not null)
            {
                query.Response.TransactionID = 0;
            }
            return Task.CompletedTask;
        }

        private static async Task CompleteDohQuerySlowAsync(Task task, QueryReceivedEventArgs query)
        {
            await task.ConfigureAwait(false);
            if (query.Response is not null)
            {
                query.Response.TransactionID = 0;
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                StopCurrentServer();
                _applied = null;
            }
            finally
            {
                _reloadLock.Release();
            }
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
