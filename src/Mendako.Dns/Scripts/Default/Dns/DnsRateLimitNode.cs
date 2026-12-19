using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Token-bucket DNS rate limiter grouped by arbitrary IPv4/IPv6 subnet prefix lengths
    /// (e.g. /32 or /24 for IPv4, /64 or /56 or /128 for IPv6).
    /// Queries within budget route to <see cref="Allowed"/> (or <see cref="Next"/>);
    /// throttled queries route to <see cref="Limited"/> (if connected) or get dropped/REFUSED.
    /// </summary>
    [ScriptNode(
        Name = "Subnet Rate Limit",
        Category = "Filters",
        Description = "Token-bucket rate limiter per arbitrary IPv4/IPv6 subnet prefix (e.g. /24, /32, /56, /64). Routes excess queries to Limited.")]
    public sealed class DnsRateLimitNode : DnsScript
    {
        private readonly ConcurrentDictionary<SubnetKey, TokenBucket> _buckets = new();
        private long _lastSweepTicks = Environment.TickCount64;

        [Property(
            Name = "Requests / Sec",
            Description = "Sustained query rate allowed per subnet bucket.",
            ShowOnNode = true,
            Live = true)]
        public int RequestsPerSecond { get; set; } = 50;

        [Property(
            Name = "Burst",
            Description = "Maximum burst size allowed before throttling begins.",
            ShowOnNode = true,
            Live = true)]
        public int Burst { get; set; } = 100;

        [Property(
            Name = "IPv4 Prefix",
            Description = "IPv4 subnet prefix length to group clients by (1-32; 32 = per IP, 24 = per /24).",
            ShowOnNode = true,
            Live = true)]
        public int IPv4PrefixLength { get; set; } = 32;

        [Property(
            Name = "IPv6 Prefix",
            Description = "IPv6 subnet prefix length to group clients by (1-128; 128 = per IP, 64 = per /64, 56 = per /56).",
            ShowOnNode = true,
            Live = true)]
        public int IPv6PrefixLength { get; set; } = 64;

        [Property(
            Name = "Max Buckets",
            Description = "Upper bound on tracked subnet buckets to prevent memory exhaustion under spoofed floods.",
            Live = true)]
        public int MaxBuckets { get; set; } = 50_000;

        [Property(
            Name = "Tracked Subnets",
            Description = "Current number of active subnet buckets in memory.",
            ReadOnly = true,
            ShowOnNode = true)]
        public int ActiveBuckets => _buckets.Count;

        [Property(Name = "Allowed", Description = "Branch executed when the client subnet is within its rate limit.")]
        public DnsScript? Allowed { get; set; }

        [Property(Name = "Limited", Description = "Branch executed when the client subnet exceeds its rate limit.")]
        public DnsScript? Limited { get; set; }

        [NodeAction(Label = "Clear Buckets", Description = "Reset all tracked subnet rate-limit counters immediately.")]
        public Task ClearBucketsAsync(CancellationToken cancellationToken = default)
        {
            _buckets.Clear();
            return Task.CompletedTask;
        }

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var clientIp = dnsContext.RemoteEndpoint?.Address;
            var allowed = clientIp is null || TryConsume(clientIp);

            if (allowed)
            {
                if (Allowed is not null)
                {
                    return Allowed.Process(dnsContext, cancellationToken);
                }

                return Next is not null
                    ? Next.Process(dnsContext, cancellationToken)
                    : ValueTask.CompletedTask;
            }

            if (Limited is not null)
            {
                return Limited.Process(dnsContext, cancellationToken);
            }

            dnsContext.Response = dnsContext.CreateResponse(ReturnCode.Refused);
            return ValueTask.CompletedTask;
        }

        private bool TryConsume(IPAddress ip)
        {
            var nowTicks = Environment.TickCount64;
            SweepIfNeeded(nowTicks);

            var key = ComputeSubnetKey(ip, Math.Clamp(IPv4PrefixLength, 1, 32), Math.Clamp(IPv6PrefixLength, 1, 128));
            var rps = Math.Max(1, RequestsPerSecond);
            var burst = Math.Max(rps, Burst);

            if (!_buckets.TryGetValue(key, out var bucket))
            {
                if (_buckets.Count >= Math.Clamp(MaxBuckets, 100, 1_000_000))
                {
                    return false;
                }

                bucket = _buckets.GetOrAdd(key, _ => new TokenBucket(burst, nowTicks));
            }

            return bucket.TryConsume(rps, burst, nowTicks);
        }

        private void SweepIfNeeded(long nowTicks)
        {
            var last = Volatile.Read(ref _lastSweepTicks);
            if (unchecked(nowTicks - last) < 60_000)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastSweepTicks, nowTicks, last) != last)
            {
                return;
            }

            foreach (var pair in _buckets)
            {
                if (unchecked(nowTicks - pair.Value.LastSeenTicks) > 120_000)
                {
                    _buckets.TryRemove(pair.Key, out _);
                }
            }
        }

        private static SubnetKey ComputeSubnetKey(IPAddress address, int v4Prefix, int v6Prefix)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                Span<byte> buf = stackalloc byte[4];
                if (!address.TryWriteBytes(buf, out _))
                {
                    return new SubnetKey(false, UInt128.Zero);
                }

                var raw = BinaryPrimitives.ReadUInt32BigEndian(buf);
                var mask = v4Prefix >= 32 ? uint.MaxValue : uint.MaxValue << (32 - v4Prefix);
                return new SubnetKey(false, raw & mask);
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                Span<byte> buf = stackalloc byte[16];
                if (!address.TryWriteBytes(buf, out _))
                {
                    return new SubnetKey(true, UInt128.Zero);
                }

                var raw = BinaryPrimitives.ReadUInt128BigEndian(buf);
                var mask = v6Prefix >= 128 ? UInt128.MaxValue : UInt128.MaxValue << (128 - v6Prefix);
                return new SubnetKey(true, raw & mask);
            }

            return new SubnetKey(false, UInt128.Zero);
        }

        private readonly record struct SubnetKey(bool IsV6, UInt128 MaskedAddress);

        private sealed class TokenBucket(double initialTokens, long nowTicks)
        {
            private readonly Lock _lock = new();
            private double _tokens = initialTokens;
            private long _lastRefillTicks = nowTicks;

            public long LastSeenTicks => Volatile.Read(ref _lastRefillTicks);

            public bool TryConsume(double ratePerSecond, double capacity, long currentTicks)
            {
                lock (_lock)
                {
                    var elapsedMs = unchecked(currentTicks - _lastRefillTicks);
                    if (elapsedMs > 0)
                    {
                        _tokens = Math.Min(capacity, _tokens + (elapsedMs / 1000.0) * ratePerSecond);
                        Volatile.Write(ref _lastRefillTicks, currentTicks);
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
