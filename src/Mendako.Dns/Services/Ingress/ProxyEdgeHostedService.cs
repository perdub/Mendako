using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Mendako.DTOs;
using Mendako.Repositories;

namespace Mendako.Services.Ingress
{
    public sealed class ProxyEdgeHostedService(
        IServiceProvider serviceProvider,
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger<ProxyEdgeHostedService> logger,
        DomainListStore? domainListStore = null) : IHostedService, IDisposable
    {
        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
        private readonly Channel<(byte Level, string Message)> _logChannel =
            Channel.CreateBounded<(byte, string)>(new BoundedChannelOptions(2048)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            });
        private readonly ConcurrentQueue<IngressTrafficEventDto> _recentEvents = new();

        private nint _engineHandle;
        private GCHandle _selfPin;
        private CancellationTokenSource? _logPumpCts;
        private Task? _logPumpTask;
        private volatile bool _nativeAvailable;
        private volatile string? _lastError;
        private int _configuredAltPort;
        private string? _lastAnyIpPrefix;
        private System.Diagnostics.Process? _ndppdProcess;

        public string KestrelHttpEndpoint =>
            $"127.0.0.1:{configuration.GetValue<int?>("Ingress:KestrelHttpPort") ?? 5080}";

        public string KestrelHttpsEndpoint =>
            $"127.0.0.1:{configuration.GetValue<int?>("Ingress:KestrelHttpsPort") ?? 5443}";

        public string? KestrelUdsPath => configuration["Ingress:KestrelUdsPath"];

        public bool IsNativeAvailable => _nativeAvailable;

        public bool IsRunning => _engineHandle != 0;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            _nativeAvailable = ProxyEdgeNative.TryProbeLibrary();
            _logPumpCts = new CancellationTokenSource();
            _logPumpTask = PumpRustLogsAsync(_logPumpCts.Token);

            if (domainListStore is not null)
            {
                domainListStore.ListsChanged += OnDomainListsChanged;
            }

            if (!_nativeAvailable)
            {
                _lastError = "Native library 'mendako_ingress' was not found next to the application.";
                var allowFallback = environment.IsDevelopment()
                    || configuration.GetValue<bool>("Ingress:AllowStandaloneFallback");
                if (!allowFallback)
                {
                    throw new FileNotFoundException(
                        "Required native ingress library 'mendako_ingress' (libmendako_ingress.so / mendako_ingress.dll) was not found.",
                        ProxyEdgeNative.LibraryName);
                }

                logger.LogWarning("mendako_ingress native library is not present; running Kestrel standalone (Development/fallback mode).");
                return;
            }

            await ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task ReloadConfigurationAsync(CancellationToken cancellationToken = default)
        {
            if (!_nativeAvailable)
            {
                return;
            }

            await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var scope = serviceProvider.CreateAsyncScope();
                var repo = scope.ServiceProvider.GetRequiredService<IngressRepository>();
                var settings = await repo.GetSettingsAsync(cancellationToken).ConfigureAwait(false);

                if (!settings.Enabled)
                {
                    Volatile.Write(ref _configuredAltPort, 0);
                    StopEngineUnsafe();
                    _lastError = null;
                    return;
                }

                var altPort = ParseEndpointPort(settings.AltQuicListen) ?? ParseEndpointPort(settings.AltTlsListen) ?? 0;
                Volatile.Write(ref _configuredAltPort, altPort);

                await EnsureIpv6AnyIpRouteAsync(settings.Ipv6HmacPrefix, cancellationToken).ConfigureAwait(false);

                var configJson = await repo.BuildNativeConfigJsonAsync(
                    KestrelHttpEndpoint,
                    KestrelHttpsEndpoint,
                    KestrelUdsPath,
                    environment.IsDevelopment(),
                    cancellationToken).ConfigureAwait(false);

                if (_engineHandle == 0)
                {
                    if (!_selfPin.IsAllocated)
                    {
                        _selfPin = GCHandle.Alloc(this);
                    }

                    unsafe
                    {
                        var handle = ProxyEdgeNative.Start(
                            configJson,
                            &OnEngineLog,
                            &OnTrafficEvent,
                            GCHandle.ToIntPtr(_selfPin),
                            out var errPtr);

                        var errMsg = ProxyEdgeNative.ConsumeOwnedString(errPtr);
                        if (handle == 0)
                        {
                            _lastError = errMsg ?? "Unknown error starting mendako_ingress";
                            logger.LogError("Failed to start mendako_ingress: {Error}", _lastError);
                            return;
                        }

                        _engineHandle = handle;
                        _lastError = null;
                    }
                }
                else
                {
                    var rc = ProxyEdgeNative.ReloadConfig(_engineHandle, configJson, out var errPtr);
                    var errMsg = ProxyEdgeNative.ConsumeOwnedString(errPtr);
                    if (rc != 0)
                    {
                        _lastError = errMsg ?? $"Reload failed with code {rc}";
                        logger.LogError("Failed to reload mendako_ingress config: {Error}", _lastError);
                    }
                    else
                    {
                        _lastError = null;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _lastError = ex.Message;
                logger.LogError(ex, "Error applying mendako_ingress configuration.");
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        private async Task EnsureIpv6AnyIpRouteAsync(string? rawPrefix, CancellationToken cancellationToken)
        {
            if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(rawPrefix))
            {
                return;
            }

            var trimmed = rawPrefix.Trim();
            if (!System.Net.IPNetwork.TryParse(trimmed, out var network)
                || network.BaseAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6
                || network.PrefixLength >= 128)
            {
                return;
            }

            var normalized = $"{network.BaseAddress}/{network.PrefixLength}";
            if (string.Equals(_lastAnyIpPrefix, normalized, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                using var process = new System.Diagnostics.Process
                {
                    StartInfo = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "ip",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    },
                };
                process.StartInfo.ArgumentList.Add("-6");
                process.StartInfo.ArgumentList.Add("route");
                process.StartInfo.ArgumentList.Add("replace");
                process.StartInfo.ArgumentList.Add("local");
                process.StartInfo.ArgumentList.Add(normalized);
                process.StartInfo.ArgumentList.Add("dev");
                process.StartInfo.ArgumentList.Add("lo");

                if (!process.Start())
                {
                    logger.LogWarning("Could not start 'ip' to configure IPv6 AnyIP route '{Prefix}'.", normalized);
                    return;
                }

                var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

                if (process.ExitCode == 0)
                {
                    _lastAnyIpPrefix = normalized;
                    logger.LogInformation("Configured IPv6 AnyIP local route '{Prefix}' on dev lo.", normalized);
                    await EnsureNdppdAsync(normalized, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    logger.LogWarning(
                        "Failed to configure IPv6 AnyIP local route '{Prefix}' on dev lo (exit {ExitCode}): {Error}. Ensure the container runs with cap_add: [NET_ADMIN].",
                        normalized,
                        process.ExitCode,
                        string.IsNullOrEmpty(stderr) ? "unknown error" : stderr);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not execute 'ip' to configure IPv6 AnyIP local route '{Prefix}'.", normalized);
            }
        }

        private async Task EnsureNdppdAsync(string normalizedPrefix, CancellationToken cancellationToken)
        {
            var iface = await DetectDefaultIpv6InterfaceAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(iface))
            {
                logger.LogWarning("Could not detect default IPv6 interface for ndppd (prefix '{Prefix}').", normalizedPrefix);
                return;
            }

            try
            {
                StopNdppdUnsafe();

                var configPath = Path.Combine(Path.GetTempPath(), "mendako-ndppd.conf");
                var configText =
                    $$"""
                    route-ttl 30000
                    proxy {{iface}} {
                        router yes
                        timeout 500
                        ttl 30000
                        rule {{normalizedPrefix}} {
                            static
                        }
                    }
                    """;
                await File.WriteAllTextAsync(configPath, configText, cancellationToken).ConfigureAwait(false);

                var proc = new System.Diagnostics.Process
                {
                    StartInfo = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "ndppd",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    },
                };
                proc.StartInfo.ArgumentList.Add("-c");
                proc.StartInfo.ArgumentList.Add(configPath);

                if (proc.Start())
                {
                    _ndppdProcess = proc;
                    logger.LogInformation("Started ndppd for IPv6 prefix '{Prefix}' on interface '{Interface}'.", normalizedPrefix, iface);
                }
                else
                {
                    proc.Dispose();
                    logger.LogWarning("Failed to start ndppd for IPv6 prefix '{Prefix}'.", normalizedPrefix);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex,
                    "Could not start ndppd for IPv6 prefix '{Prefix}' on '{Interface}'. Ensure container has cap_add: [NET_ADMIN, NET_RAW].",
                    normalizedPrefix,
                    iface);
            }
        }

        private static async Task<string?> DetectDefaultIpv6InterfaceAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var process = new System.Diagnostics.Process
                {
                    StartInfo = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "ip",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    },
                };
                process.StartInfo.ArgumentList.Add("-6");
                process.StartInfo.ArgumentList.Add("route");
                process.StartInfo.ArgumentList.Add("show");
                process.StartInfo.ArgumentList.Add("default");

                if (!process.Start())
                {
                    return null;
                }

                var output = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    return null;
                }

                var tokens = output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i < tokens.Length - 1; i++)
                {
                    if (string.Equals(tokens[i], "dev", StringComparison.Ordinal))
                    {
                        return tokens[i + 1];
                    }
                }
            }
            catch
            {
                // Best-effort auto-detection
            }

            return null;
        }

        private void StopNdppdUnsafe()
        {
            var proc = _ndppdProcess;
            _ndppdProcess = null;
            if (proc is null)
            {
                return;
            }

            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort cleanup
            }
            finally
            {
                proc.Dispose();
            }
        }

        public ushort? GetConfiguredAltPort()
        {
            var p = Volatile.Read(ref _configuredAltPort);
            return p is >= 1 and <= 65535 ? (ushort)p : null;
        }

        public bool TryAllowClient(IPAddress clientIp, string? sni, int ttlSeconds = 300)
        {
            var handle = Volatile.Read(ref _engineHandle);
            if (handle == 0)
            {
                return false;
            }

            var ip = clientIp.IsIPv4MappedToIPv6 ? clientIp.MapToIPv4() : clientIp;
            var ttl = ttlSeconds <= 0 ? 300UL : (ulong)ttlSeconds;
            return ProxyEdgeNative.AllowClient(handle, ip.ToString(), string.IsNullOrWhiteSpace(sni) ? null : sni, ttl) == 0;
        }

        public IPAddress? TryComputeIpv6Token(string? sni, long? unixTs = null)
        {
            var handle = Volatile.Read(ref _engineHandle);
            if (handle == 0)
            {
                return null;
            }

            var ts = unixTs.HasValue && unixTs.Value > 0
                ? (ulong)unixTs.Value
                : (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var ptr = ProxyEdgeNative.ComputeIpv6Token(handle, string.IsNullOrWhiteSpace(sni) ? null : sni, ts);
            var raw = ProxyEdgeNative.ConsumeOwnedString(ptr);
            return IPAddress.TryParse(raw, out var ip) ? ip : null;
        }

        public IPAddress? TryComputeIpv4Target(string? sni, long? unixTs = null)
        {
            var handle = Volatile.Read(ref _engineHandle);
            if (handle == 0)
            {
                return null;
            }

            var ts = unixTs.HasValue && unixTs.Value > 0
                ? (ulong)unixTs.Value
                : (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var ptr = ProxyEdgeNative.ComputeIpv4Target(handle, string.IsNullOrWhiteSpace(sni) ? null : sni, ts);
            var raw = ProxyEdgeNative.ConsumeOwnedString(ptr);
            return IPAddress.TryParse(raw, out var ip) ? ip : null;
        }

        private static int? ParseEndpointPort(string? endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return null;
            }

            var s = endpoint.Trim();
            var colon = s.LastIndexOf(':');
            if (colon >= 0 && colon + 1 < s.Length && int.TryParse(s[(colon + 1)..], out var port) && port is >= 1 and <= 65535)
            {
                return port;
            }
            return null;
        }

        public IngressStatusDto GetStatusSnapshot()
        {
            IngressRuntimeStatsDto stats = new(0, 0, 0, 0, 0, 0, 0, 0, 0);
            if (_engineHandle != 0)
            {
                var jsonPtr = ProxyEdgeNative.GetStatsJson(_engineHandle);
                var json = ProxyEdgeNative.ConsumeOwnedString(jsonPtr);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        var parsed = JsonSerializer.Deserialize<NativeStatsPayload>(json, WebJson);
                        if (parsed is not null)
                        {
                            stats = new IngressRuntimeStatsDto(
                                parsed.active_tcp_conns,
                                parsed.total_tcp_conns,
                                parsed.active_udp_sessions,
                                parsed.total_udp_sessions,
                                parsed.active_tunnels,
                                parsed.route_drops,
                                parsed.bytes_tx,
                                parsed.bytes_rx,
                                parsed.dropped_events);
                        }
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed stats snapshot
                    }
                }
            }

            return new IngressStatusDto(
                NativeLibraryLoaded: _nativeAvailable,
                EngineRunning: _engineHandle != 0,
                LastError: _lastError,
                KestrelHttpEndpoint: KestrelHttpEndpoint,
                KestrelHttpsEndpoint: KestrelHttpsEndpoint,
                Stats: stats,
                RecentEvents: _recentEvents.Reverse().ToList());
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (domainListStore is not null)
            {
                domainListStore.ListsChanged -= OnDomainListsChanged;
            }

            await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                StopEngineUnsafe();
            }
            finally
            {
                _lifecycleLock.Release();
            }

            if (_logPumpCts is not null)
            {
                await _logPumpCts.CancelAsync().ConfigureAwait(false);
                if (_logPumpTask is not null)
                {
                    try
                    {
                        await _logPumpTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected
                    }
                }
                _logPumpCts.Dispose();
                _logPumpCts = null;
            }
        }

        public void Dispose()
        {
            if (domainListStore is not null)
            {
                domainListStore.ListsChanged -= OnDomainListsChanged;
            }

            StopEngineUnsafe();
            _logPumpCts?.Cancel();
            _logPumpCts?.Dispose();
            _lifecycleLock.Dispose();
        }

        private void OnDomainListsChanged()
        {
            if (!_nativeAvailable || Volatile.Read(ref _engineHandle) == 0)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await ReloadConfigurationAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Background reload of mendako_ingress after domain list update failed.");
                }
            });
        }

        private void StopEngineUnsafe()
        {
            StopNdppdUnsafe();

            if (_engineHandle != 0)
            {
                ProxyEdgeNative.Stop(_engineHandle);
                _engineHandle = 0;
            }

            if (_selfPin.IsAllocated)
            {
                _selfPin.Free();
            }
        }

        private async Task PumpRustLogsAsync(CancellationToken cancellationToken)
        {
            await foreach (var (level, msg) in _logChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                switch (level)
                {
                    case 4:
                        logger.LogError("{Message}", msg);
                        break;
                    case 3:
                        logger.LogWarning("{Message}", msg);
                        break;
                    case 2:
                        logger.LogInformation("{Message}", msg);
                        break;
                    default:
                        logger.LogDebug("{Message}", msg);
                        break;
                }
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static unsafe void OnEngineLog(nint userData, byte level, byte* utf8Ptr, nuint len)
        {
            if (userData == 0)
            {
                return;
            }

            var pin = GCHandle.FromIntPtr(userData);
            if (pin.Target is not ProxyEdgeHostedService service)
            {
                return;
            }

            var text = ProxyEdgeNative.ReadUtf8Slice(utf8Ptr, len);
            service._logChannel.Writer.TryWrite((level, text));
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static unsafe void OnTrafficEvent(nint userData, byte* jsonPtr, nuint len)
        {
            if (userData == 0)
            {
                return;
            }

            var pin = GCHandle.FromIntPtr(userData);
            if (pin.Target is not ProxyEdgeHostedService service)
            {
                return;
            }

            var json = ProxyEdgeNative.ReadUtf8Slice(jsonPtr, len);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            try
            {
                var items = JsonSerializer.Deserialize<List<NativeTrafficEventPayload>>(json, WebJson);
                if (items is null)
                {
                    return;
                }

                var now = DateTime.UtcNow;
                foreach (var item in items)
                {
                    service._recentEvents.Enqueue(new IngressTrafficEventDto(
                        item.protocol,
                        item.client,
                        item.server_name,
                        item.target,
                        item.rule,
                        item.status,
                        now,
                        item.has_ech));
                    while (service._recentEvents.Count > 100)
                    {
                        service._recentEvents.TryDequeue(out _);
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed batch
            }
        }

        private sealed record NativeStatsPayload(
            ulong active_tcp_conns,
            ulong total_tcp_conns,
            ulong active_udp_sessions,
            ulong total_udp_sessions,
            ulong active_tunnels,
            ulong route_drops,
            ulong bytes_tx,
            ulong bytes_rx,
            ulong dropped_events);

        private sealed record NativeTrafficEventPayload(
            string protocol,
            string client,
            string? server_name,
            bool has_ech,
            string target,
            string rule,
            string status);
    }
}
