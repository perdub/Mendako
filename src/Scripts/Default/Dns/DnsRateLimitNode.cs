using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    public enum RateLimitScope
    {
        ClientIp = 0,
        Subnet24Or48 = 1,
        ClientIpAndDomain = 2,
    }

    public enum RateLimitAction
    {
        Refuse = 0,
        SlipToTcp = 1,
        Drop = 2,
        RouteOnly = 3,
    }

    /// <summary>
    /// Token-bucket DNS rate limiter supporting per-IP, /24//48 subnet, and per-IP+domain limits.
    /// Allowed queries continue via <see cref="DnsScript.Next"/>; throttled queries trigger the configured
    /// <see cref="Action"/> and/or optional <see cref="OnExceeded"/> branch.
    /// </summary>
    [ScriptNode(Name = "Rate Limiter", Category = "Security", Description = "Per-IP / subnet / domain token-bucket DNS rate limiter. Limits UDP floods with Refuse, Slip-to-TCP, Drop, or On Exceeded.")]
    public sealed class DnsRateLimitNode : DnsScript
    {
        private readonly ConcurrentDictionary<string, TokenBucket> _buckets = new(StringComparer.Ordinal);
        private int _cleanupRunning;
        private long _lastCleanupTickMs;

        [Property(Name = "Requests Per Window", Description = "Maximum burst and refill budget allowed per window.")]
        public int RequestsPerWindow { get; set; } = 60;

        [Property(Name = "Window (Seconds)", Description = "Refill window duration in seconds.")]
        public int WindowSeconds { get; set; } = 10;

        [Property(Name = "Scope", Description = "How queries are grouped for rate limiting.")]
        public RateLimitScope Scope { get; set; } = RateLimitScope.ClientIp;

        [Property(Name = "On Limit Action", Description = "Response action when rate limit is exceeded (ignored if RouteOnly).")]
        public RateLimitAction Action { get; set; } = RateLimitAction.Refuse;

        [Property(Name = "Ignore Loopback", Description = "Bypass rate limiting for loopback addresses (127.0.0.1 / ::1).")]
        public bool IgnoreLoopback { get; set; } = true;

        [Property(Name = "Max Tracked Clients", Description = "Upper cap on tracked client buckets to bound memory under IP spoofing floods.")]
        public int MaxTrackedClients { get; set; } = 10_000;

        [Property(Name = "On Exceeded", Description = "Optional branch executed when the request exceeds the rate limit.")]
        public DnsScript? OnExceeded { get; set; }

        public override ValueTask Init()
        {
            _buckets.Clear();
            return ValueTask.CompletedTask;
        }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var ip = NormalizeIp(dnsContext.RemoteEndpoint?.Address);
            if (IgnoreLoopback && ip is not null && IPAddress.IsLoopback(ip))
            {
                if (Next is not null)
                {
                    await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            var capacity = Math.Max(1, RequestsPerWindow);
            var windowSec = Math.Max(1, WindowSeconds);
            var refillPerMs = (double)capacity / (windowSec * 1000.0);
            var nowMs = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

            var key = BuildBucketKey(ip, dnsContext.NormalizedDomain);
            var bucket = _buckets.GetOrAdd(key, _ => new TokenBucket(capacity, nowMs));

            MaybeCleanupExpiredBuckets(nowMs, windowSec);

            if (bucket.TryConsume(capacity, refillPerMs, nowMs))
            {
                if (Next is not null)
                {
                    await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            ApplyExceededAction(dnsContext);

            if (OnExceeded is not null)
            {
                await OnExceeded.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }

        private void ApplyExceededAction(DnsContext dnsContext)
        {
            dnsContext.ResolutionSource = "RateLimited";
            switch (Action)
            {
                case RateLimitAction.Refuse:
                    dnsContext.Response = dnsContext.CreateResponse(ReturnCode.Refused);
                    break;

                case RateLimitAction.SlipToTcp:
                    if (dnsContext.TransportProtocol == TransportProtocol.Udp)
                    {
                        dnsContext.TcpUpgrade();
                    }
                    else
                    {
                        dnsContext.Response = dnsContext.CreateResponse(ReturnCode.Refused);
                    }
                    break;

                case RateLimitAction.Drop:
                    dnsContext.Response = null!;
                    break;

                case RateLimitAction.RouteOnly:
                    break;
            }
        }

        private string BuildBucketKey(IPAddress? ip, string normalizedDomain)
        {
            var addressPart = ip is null
                ? "unknown"
                : Scope == RateLimitScope.Subnet24Or48
                    ? FormatSubnet(ip)
                    : ip.ToString();

            return Scope == RateLimitScope.ClientIpAndDomain
                ? $"{addressPart}|{normalizedDomain}"
                : addressPart;
        }

        private static IPAddress? NormalizeIp(IPAddress? ip)
        {
            if (ip is null)
            {
                return null;
            }

            return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        }

        private static string FormatSubnet(IPAddress ip)
        {
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var bytes = ip.GetAddressBytes();
                return $"{bytes[0]}.{bytes[1]}.{bytes[2]}.0/24";
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var bytes = ip.GetAddressBytes();
                Array.Clear(bytes, 6, 10);
                return $"{new IPAddress(bytes)}/48";
            }

            return ip.ToString();
        }

        private void MaybeCleanupExpiredBuckets(long nowMs, int windowSec)
        {
            var maxTracked = Math.Max(128, MaxTrackedClients);
            var staleThresholdMs = Math.Max(60_000L, windowSec * 3_000L);
            var elapsedSinceCleanup = nowMs - Volatile.Read(ref _lastCleanupTickMs);

            if (_buckets.Count <= maxTracked && elapsedSinceCleanup < staleThresholdMs)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _cleanupRunning, 1, 0) != 0)
            {
                return;
            }

            try
            {
                Volatile.Write(ref _lastCleanupTickMs, nowMs);
                foreach (var kvp in _buckets)
                {
                    if (nowMs - kvp.Value.LastSeenMs > staleThresholdMs)
                    {
                        _buckets.TryRemove(kvp.Key, out _);
                    }
                }

                if (_buckets.Count > maxTracked)
                {
                    var overflow = _buckets.Count - maxTracked;
                    foreach (var kvp in _buckets)
                    {
                        if (overflow <= 0)
                        {
                            break;
                        }

                        if (_buckets.TryRemove(kvp.Key, out _))
                        {
                            overflow--;
                        }
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _cleanupRunning, 0);
            }
        }

        private sealed class TokenBucket(double initialTokens, long nowMs)
        {
            private readonly Lock _lock = new();
            private double _tokens = initialTokens;
            private long _lastRefillMs = nowMs;

            public long LastSeenMs => Volatile.Read(ref _lastRefillMs);

            public bool TryConsume(double capacity, double refillPerMs, long currentMs)
            {
                lock (_lock)
                {
                    var elapsed = Math.Max(0, currentMs - _lastRefillMs);
                    if (elapsed > 0)
                    {
                        _tokens = Math.Min(capacity, _tokens + elapsed * refillPerMs);
                        _lastRefillMs = currentMs;
                    }

                    if (_tokens >= 1.0)
                    {
                        _tokens -= 1.0;
                        return true;
                    }

                    return false;
                }
            }
        }
    }
}
