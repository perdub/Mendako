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

        private readonly ReaderWriterLockSlim _handleLock = new();
        private nint _engineHandle;
        private GCHandle _selfPin;
        private CancellationTokenSource? _logPumpCts;
        private Task? _logPumpTask;
        private volatile bool _nativeAvailable;
        private volatile string? _lastError;
        private int _configuredAltPort;
        private string? _configuredEchConfigBase64;
        private string? _lastAnyIpPrefix;
        private System.Diagnostics.Process? _ndppdProcess;

        public string KestrelHttpEndpoint =>
            $"127.0.0.1:{configuration.GetValue<int?>("Ingress:KestrelHttpPort") ?? 5080}";

        public string KestrelHttpsEndpoint =>
            $"127.0.0.1:{configuration.GetValue<int?>("Ingress:KestrelHttpsPort") ?? 5443}";

        public string? KestrelUdsPath => configuration["Ingress:KestrelUdsPath"];

        public bool IsNativeAvailable => _nativeAvailable;

        public bool IsRunning => Volatile.Read(ref _engineHandle) != 0;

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

        public async Task<bool> ReloadConfigurationAsync(CancellationToken cancellationToken = default)
        {
            await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var scope = serviceProvider.CreateAsyncScope();
                var repo = scope.ServiceProvider.GetRequiredService<IngressRepository>();
                var settings = await repo.GetSettingsAsync(cancellationToken).ConfigureAwait(false);

                if (!settings.Enabled)
                {
                    Volatile.Write(ref _configuredAltPort, 0);
                    Volatile.Write(ref _configuredEchConfigBase64, null);
                    StopEngineUnsafe();
                    _lastError = null;
                    return true;
                }

                if (!_nativeAvailable)
                {
                    _lastError = "Native library mendako_ingress is unavailable.";
                    return false;
                }

                var altPort = ParseEndpointPort(settings.AltQuicListen) ?? ParseEndpointPort(settings.AltTlsListen) ?? 0;

                var echConfigB64 = settings.MitmEchEnabled && !string.IsNullOrWhiteSpace(settings.MitmEchConfigListBase64)
                    ? settings.MitmEchConfigListBase64.Trim()
                    : null;

                await EnsureIpv6AnyIpRouteAsync(settings, cancellationToken).ConfigureAwait(false);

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
                            return false;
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
                        return false;
                    }
                }

                _lastError = null;
                Volatile.Write(ref _configuredAltPort, altPort);
                Volatile.Write(ref _configuredEchConfigBase64, echConfigB64);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _lastError = ex.Message;
                logger.LogError(ex, "Error applying mendako_ingress configuration.");
                return false;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        private async Task EnsureIpv6AnyIpRouteAsync(IngressSettingsDto settings, CancellationToken cancellationToken)
        {
            if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(settings.Ipv6HmacPrefix))
            {
                return;
            }

            var normalized = ComputeNarrowedAnyIpPrefix(settings);
            if (normalized is null)
            {
                return;
            }

            if (string.Equals(_lastAnyIpPrefix, normalized, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                // Clean up a wider/stale local route (e.g. an earlier /64 route) before adding the narrowed prefix.
                var prevPrefix = _lastAnyIpPrefix;
                if (!string.IsNullOrEmpty(prevPrefix))
                {
                    await RunIpCommandAsync(["-6", "route", "del", "local", prevPrefix, "dev", "lo"], cancellationToken)
                        .ConfigureAwait(false);
                }

                // Also remove any leftover /64 local route from earlier builds if we narrowed it (e.g. /64 -> /72).
                if (System.Net.IPNetwork.TryParse(settings.Ipv6HmacPrefix.Trim(), out var baseNet))
                {
                    var widerPrefix = $"{baseNet.BaseAddress}/{baseNet.PrefixLength}";
                    if (!string.Equals(widerPrefix, normalized, StringComparison.Ordinal))
                    {
                        await RunIpCommandAsync(["-6", "route", "del", "local", widerPrefix, "dev", "lo"], cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                var (exitCode, stderr) = await RunIpCommandAsync(
                    ["-6", "route", "replace", "local", normalized, "dev", "lo"],
                    cancellationToken).ConfigureAwait(false);

                if (exitCode == 0)
                {
                    _lastAnyIpPrefix = normalized;
                    logger.LogInformation("Configured IPv6 AnyIP local route '{Prefix}' on dev lo.", normalized);
                    await EnsureNdppdAsync(normalized, cancellationToken).ConfigureAwait(false);
                }
                else if (exitCode >= 0)
                {
                    logger.LogWarning(
                        "Failed to configure IPv6 AnyIP local route '{Prefix}' on dev lo (exit {ExitCode}): {Error}. Ensure the container runs with cap_add: [NET_ADMIN].",
                        normalized,
                        exitCode,
                        string.IsNullOrEmpty(stderr) ? "unknown error" : stderr);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not execute 'ip' to configure IPv6 AnyIP local route '{Prefix}'.", normalized);
            }
        }

        internal static string? ComputeNarrowedAnyIpPrefix(IngressSettingsDto settings)
        {
            if (string.IsNullOrWhiteSpace(settings.Ipv6HmacPrefix))
            {
                return null;
            }

            if (!System.Net.IPNetwork.TryParse(settings.Ipv6HmacPrefix.Trim(), out var network)
                || network.BaseAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6
                || network.PrefixLength >= 120)
            {
                return null;
            }

            var prefixLen = network.PrefixLength;
            var availHostBits = 128 - prefixLen;
            if (availHostBits < 4)
            {
                return null;
            }

            var maxFixed = availHostBits - 4;
            var topBits = Math.Clamp(settings.Ipv6IidTopFixedBits, 0, maxFixed);

            Span<byte> addrBytes = stackalloc byte[16];
            if (!network.BaseAddress.TryWriteBytes(addrBytes, out _))
            {
                return null;
            }

            var u128 = System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(addrBytes);
            var netMask = prefixLen == 0 ? UInt128.Zero : (UInt128.MaxValue << (128 - prefixLen));
            u128 &= netMask;

            var targetLen = prefixLen;
            if (topBits > 0)
            {
                var topVal = ParseHexUInt64(settings.Ipv6IidTopFixedValue);
                var valMask = topBits >= 64 ? ulong.MaxValue : (1UL << topBits) - 1UL;
                var shift = 128 - prefixLen - topBits;
                u128 |= ((UInt128)(topVal & valMask)) << shift;
                targetLen = prefixLen + topBits;
            }

            System.Buffers.Binary.BinaryPrimitives.WriteUInt128BigEndian(addrBytes, u128);
            var targetAddr = new IPAddress(addrBytes);
            return $"{targetAddr}/{targetLen}";
        }

        private static ulong ParseHexUInt64(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return 0;
            }

            var s = raw.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                s = s[2..];
            }

            return ulong.TryParse(s, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var v)
                ? v
                : 0;
        }

        private static async Task<(int ExitCode, string Stderr)> RunIpCommandAsync(
            string[] args,
            CancellationToken cancellationToken)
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
            foreach (var arg in args)
            {
                process.StartInfo.ArgumentList.Add(arg);
            }

            if (!process.Start())
            {
                return (-1, "Failed to start 'ip'");
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await stdoutTask.ConfigureAwait(false);
            var stderr = (await stderrTask.ConfigureAwait(false)).Trim();
            return (process.ExitCode, stderr);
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

        public string? GetConfiguredEchConfigBase64()
        {
            return Volatile.Read(ref _configuredEchConfigBase64);
        }

        public bool TryAllowClient(IPAddress clientIp, string? sni, int ttlSeconds = 300)
        {
            var ip = clientIp.IsIPv4MappedToIPv6 ? clientIp.MapToIPv4() : clientIp;
            var ttl = ttlSeconds <= 0 ? 300UL : (ulong)ttlSeconds;
            var normalizedSni = string.IsNullOrWhiteSpace(sni) ? null : sni;

            _handleLock.EnterReadLock();
            try
            {
                var handle = _engineHandle;
                if (handle == 0)
                {
                    return false;
                }

                return ProxyEdgeNative.AllowClient(handle, ip.ToString(), normalizedSni, ttl) == 0;
            }
            finally
            {
                _handleLock.ExitReadLock();
            }
        }

        public int ClearCertCache()
        {
            if (!_nativeAvailable)
            {
                return 0;
            }

            _handleLock.EnterReadLock();
            try
            {
                var handle = _engineHandle;
                return handle == 0 ? 0 : ProxyEdgeNative.ClearCertCache(handle);
            }
            finally
            {
                _handleLock.ExitReadLock();
            }
        }

        public string ListConnectionsJson()
        {
            if (!_nativeAvailable)
            {
                return "[]";
            }

            _handleLock.EnterReadLock();
            try
            {
                var handle = _engineHandle;
                if (handle == 0)
                {
                    return "[]";
                }

                return ProxyEdgeNative.ConsumeOwnedString(ProxyEdgeNative.ListConnectionsJson(handle)) ?? "[]";
            }
            finally
            {
                _handleLock.ExitReadLock();
            }
        }

        public int KillConnection(ulong connId)
        {
            if (!_nativeAvailable)
            {
                return 1;
            }

            _handleLock.EnterReadLock();
            try
            {
                var handle = _engineHandle;
                return handle == 0 ? 1 : ProxyEdgeNative.KillConnection(handle, connId);
            }
            finally
            {
                _handleLock.ExitReadLock();
            }
        }

        public int SetConnectionDegradation(ulong connId, string profileJson)
        {
            if (!_nativeAvailable)
            {
                return 1;
            }

            _handleLock.EnterReadLock();
            try
            {
                var handle = _engineHandle;
                return handle == 0 ? 1 : ProxyEdgeNative.SetConnectionDegradation(handle, connId, profileJson);
            }
            finally
            {
                _handleLock.ExitReadLock();
            }
        }

        public string GetRotoErrorsJson()
        {
            if (!_nativeAvailable)
            {
                return "{}";
            }

            _handleLock.EnterReadLock();
            try
            {
                var handle = _engineHandle;
                if (handle == 0)
                {
                    return "{}";
                }

                return ProxyEdgeNative.ConsumeOwnedString(ProxyEdgeNative.GetRotoErrorsJson(handle)) ?? "{}";
            }
            finally
            {
                _handleLock.ExitReadLock();
            }
        }

        public string GenerateEchKeyJson(string publicName, byte configId = 1)
        {
            if (!_nativeAvailable)
            {
                throw new InvalidOperationException("Native library 'mendako_ingress' is not available.");
            }

            var ptr = ProxyEdgeNative.GenerateEchKeyJson(publicName, configId, out var errPtr);
            if (ptr == 0)
            {
                var err = ProxyEdgeNative.ConsumeOwnedString(errPtr) ?? "Unknown ECH key generation error.";
                throw new InvalidOperationException(err);
            }

            return ProxyEdgeNative.ConsumeOwnedString(ptr)
                ?? throw new InvalidOperationException("Empty ECH key generation response.");
        }

        public IPAddress? TryComputeIpv6Token(string? sni, long? unixTs = null)
        {
            var ts = unixTs.HasValue && unixTs.Value > 0
                ? (ulong)unixTs.Value
                : (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var normalizedSni = string.IsNullOrWhiteSpace(sni) ? null : sni;

            string? raw;
            _handleLock.EnterReadLock();
            try
            {
                var handle = _engineHandle;
                if (handle == 0)
                {
                    return null;
                }

                var ptr = ProxyEdgeNative.ComputeIpv6Token(handle, normalizedSni, ts);
                raw = ProxyEdgeNative.ConsumeOwnedString(ptr);
            }
            finally
            {
                _handleLock.ExitReadLock();
            }

            return IPAddress.TryParse(raw, out var ip) ? ip : null;
        }

        public IPAddress? TryComputeIpv4Target(string? sni, long? unixTs = null)
        {
            var ts = unixTs.HasValue && unixTs.Value > 0
                ? (ulong)unixTs.Value
                : (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var normalizedSni = string.IsNullOrWhiteSpace(sni) ? null : sni;

            string? raw;
            _handleLock.EnterReadLock();
            try
            {
                var handle = _engineHandle;
                if (handle == 0)
                {
                    return null;
                }

                var ptr = ProxyEdgeNative.ComputeIpv4Target(handle, normalizedSni, ts);
                raw = ProxyEdgeNative.ConsumeOwnedString(ptr);
            }
            finally
            {
                _handleLock.ExitReadLock();
            }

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
            string? json = null;
            bool running;

            _handleLock.EnterReadLock();
            try
            {
                var handle = _engineHandle;
                running = handle != 0;
                if (running)
                {
                    var jsonPtr = ProxyEdgeNative.GetStatsJson(handle);
                    json = ProxyEdgeNative.ConsumeOwnedString(jsonPtr);
                }
            }
            finally
            {
                _handleLock.ExitReadLock();
            }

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
                            parsed.dropped_events,
                            parsed.mitm_ready,
                            parsed.ca_loaded,
                            parsed.ech_keys_loaded,
                            parsed.quic_mitm_ready,
                            parsed.quic_mitm_port,
                            parsed.leaf_cert_cache_len,
                            parsed.roto_error_count);
                    }
                }
                catch (JsonException)
                {
                    // Ignore malformed stats snapshot
                }
            }

            return new IngressStatusDto(
                NativeLibraryLoaded: _nativeAvailable,
                EngineRunning: running,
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
            _handleLock.Dispose();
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

            nint handleToStop;
            _handleLock.EnterWriteLock();
            try
            {
                handleToStop = _engineHandle;
                _engineHandle = 0;
            }
            finally
            {
                _handleLock.ExitWriteLock();
            }

            if (handleToStop != 0)
            {
                ProxyEdgeNative.Stop(handleToStop);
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
            ulong dropped_events,
            bool mitm_ready = false,
            bool ca_loaded = false,
            bool ech_keys_loaded = false,
            bool quic_mitm_ready = false,
            ushort quic_mitm_port = 0,
            int leaf_cert_cache_len = 0,
            int roto_error_count = 0);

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
