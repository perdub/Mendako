using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Mendako.Dns.Filtering
{
    /// <summary>
    /// Immutable, allocation-free IPv4/IPv6 range set backed by sorted, merged,
    /// non-overlapping intervals (<see cref="uint"/> for IPv4, <see cref="UInt128"/> for IPv6).
    /// Exclusions are subtracted once at build time so runtime lookups are a single O(log N) binary search.
    /// </summary>
    public sealed class IpRangeSet
    {
        public static readonly IpRangeSet Empty = new([], []);

        private readonly RangeV4[] _v4;
        private readonly RangeV6[] _v6;

        internal IpRangeSet(RangeV4[] v4, RangeV6[] v6)
        {
            _v4 = v4;
            _v6 = v6;
        }

        public int V4RangeCount => _v4.Length;

        public int V6RangeCount => _v6.Length;

        public int TotalRangeCount => _v4.Length + _v6.Length;

        public bool Contains(string ipString)
        {
            return IPAddress.TryParse(ipString.Trim(), out var ip) && Contains(ip);
        }

        public bool Contains(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                if (_v4.Length == 0)
                {
                    return false;
                }

                Span<byte> buf = stackalloc byte[4];
                if (!address.TryWriteBytes(buf, out _))
                {
                    return false;
                }

                var key = BinaryPrimitives.ReadUInt32BigEndian(buf);
                return ContainsV4(_v4, key);
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (_v6.Length == 0)
                {
                    return false;
                }

                Span<byte> buf = stackalloc byte[16];
                if (!address.TryWriteBytes(buf, out _))
                {
                    return false;
                }

                var key = BinaryPrimitives.ReadUInt128BigEndian(buf);
                return ContainsV6(_v6, key);
            }

            return false;
        }

        internal static bool TryParseV4(ReadOnlySpan<char> token, out RangeV4 range)
        {
            range = default;
            if (!TryParseRangeCore(token, out var startIp, out var endIp))
            {
                return false;
            }

            if (startIp.IsIPv4MappedToIPv6)
            {
                startIp = startIp.MapToIPv4();
            }

            if (endIp.IsIPv4MappedToIPv6)
            {
                endIp = endIp.MapToIPv4();
            }

            if (startIp.AddressFamily != AddressFamily.InterNetwork || endIp.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            Span<byte> startBuf = stackalloc byte[4];
            Span<byte> endBuf = stackalloc byte[4];
            if (!startIp.TryWriteBytes(startBuf, out _) || !endIp.TryWriteBytes(endBuf, out _))
            {
                return false;
            }

            var s = BinaryPrimitives.ReadUInt32BigEndian(startBuf);
            var e = BinaryPrimitives.ReadUInt32BigEndian(endBuf);
            if (s > e)
            {
                (s, e) = (e, s);
            }

            range = new RangeV4(s, e);
            return true;
        }

        internal static bool TryParseV6(ReadOnlySpan<char> token, out RangeV6 range)
        {
            range = default;
            if (!TryParseRangeCore(token, out var startIp, out var endIp))
            {
                return false;
            }

            if (startIp.AddressFamily != AddressFamily.InterNetworkV6 || endIp.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return false;
            }

            if (startIp.IsIPv4MappedToIPv6 && endIp.IsIPv4MappedToIPv6)
            {
                return false;
            }

            Span<byte> startBuf = stackalloc byte[16];
            Span<byte> endBuf = stackalloc byte[16];
            if (!startIp.TryWriteBytes(startBuf, out _) || !endIp.TryWriteBytes(endBuf, out _))
            {
                return false;
            }

            var s = BinaryPrimitives.ReadUInt128BigEndian(startBuf);
            var e = BinaryPrimitives.ReadUInt128BigEndian(endBuf);
            if (s > e)
            {
                (s, e) = (e, s);
            }

            range = new RangeV6(s, e);
            return true;
        }

        public static bool IsValidEntry(string? token)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            var span = token.AsSpan().Trim();
            return TryParseV4(span, out _) || TryParseV6(span, out _);
        }

        private static bool TryParseRangeCore(ReadOnlySpan<char> token, out IPAddress startIp, out IPAddress endIp)
        {
            startIp = IPAddress.None;
            endIp = IPAddress.None;
            var span = token.Trim();
            if (span.IsEmpty)
            {
                return false;
            }

            // Range format: start-end (e.g. 192.168.1.10-192.168.1.50 or 2001:db8::1-2001:db8::ff)
            var dashIdx = span.IndexOf('-');
            if (dashIdx > 0 && dashIdx < span.Length - 1)
            {
                var left = span[..dashIdx].Trim();
                var right = span[(dashIdx + 1)..].Trim();
                if (IPAddress.TryParse(left, out var s) && IPAddress.TryParse(right, out var e))
                {
                    startIp = s;
                    endIp = e;
                    return true;
                }

                return false;
            }

            // CIDR format: ip/prefix
            var slashIdx = span.IndexOf('/');
            if (slashIdx > 0)
            {
                if (!IPNetwork.TryParse(span, out var network))
                {
                    return false;
                }

                var baseIp = network.BaseAddress;
                if (baseIp.AddressFamily == AddressFamily.InterNetwork)
                {
                    Span<byte> buf = stackalloc byte[4];
                    if (!baseIp.TryWriteBytes(buf, out _))
                    {
                        return false;
                    }

                    var startVal = BinaryPrimitives.ReadUInt32BigEndian(buf);
                    var mask = network.PrefixLength == 0 ? 0u : uint.MaxValue << (32 - network.PrefixLength);
                    var networkStart = startVal & mask;
                    var networkEnd = networkStart | ~mask;

                    Span<byte> startBytes = stackalloc byte[4];
                    Span<byte> endBytes = stackalloc byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(startBytes, networkStart);
                    BinaryPrimitives.WriteUInt32BigEndian(endBytes, networkEnd);
                    startIp = new IPAddress(startBytes);
                    endIp = new IPAddress(endBytes);
                    return true;
                }

                if (baseIp.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    Span<byte> buf = stackalloc byte[16];
                    if (!baseIp.TryWriteBytes(buf, out _))
                    {
                        return false;
                    }

                    var startVal = BinaryPrimitives.ReadUInt128BigEndian(buf);
                    var mask = network.PrefixLength == 0 ? UInt128.Zero : UInt128.MaxValue << (128 - network.PrefixLength);
                    var networkStart = startVal & mask;
                    var networkEnd = networkStart | ~mask;

                    Span<byte> startBytes = stackalloc byte[16];
                    Span<byte> endBytes = stackalloc byte[16];
                    BinaryPrimitives.WriteUInt128BigEndian(startBytes, networkStart);
                    BinaryPrimitives.WriteUInt128BigEndian(endBytes, networkEnd);
                    startIp = new IPAddress(startBytes);
                    endIp = new IPAddress(endBytes);
                    return true;
                }

                return false;
            }

            // Single IP
            if (IPAddress.TryParse(span, out var single))
            {
                startIp = single;
                endIp = single;
                return true;
            }

            return false;
        }

        private static bool ContainsV4(RangeV4[] ranges, uint value)
        {
            var lo = 0;
            var hi = ranges.Length - 1;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                var r = ranges[mid];
                if (value < r.Start)
                {
                    hi = mid - 1;
                }
                else if (value > r.End)
                {
                    lo = mid + 1;
                }
                else
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ContainsV6(RangeV6[] ranges, UInt128 value)
        {
            var lo = 0;
            var hi = ranges.Length - 1;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                var r = ranges[mid];
                if (value < r.Start)
                {
                    hi = mid - 1;
                }
                else if (value > r.End)
                {
                    lo = mid + 1;
                }
                else
                {
                    return true;
                }
            }

            return false;
        }

        internal static RangeV4[] MergeV4(List<RangeV4> list)
        {
            if (list.Count == 0)
            {
                return [];
            }

            list.Sort(static (a, b) =>
            {
                var c = a.Start.CompareTo(b.Start);
                return c != 0 ? c : a.End.CompareTo(b.End);
            });

            var merged = new List<RangeV4>(list.Count) { list[0] };
            for (var i = 1; i < list.Count; i++)
            {
                var last = merged[^1];
                var cur = list[i];
                if (cur.Start <= last.End || (last.End < uint.MaxValue && cur.Start == last.End + 1))
                {
                    merged[^1] = new RangeV4(last.Start, Math.Max(last.End, cur.End));
                }
                else
                {
                    merged.Add(cur);
                }
            }

            return [.. merged];
        }

        internal static RangeV6[] MergeV6(List<RangeV6> list)
        {
            if (list.Count == 0)
            {
                return [];
            }

            list.Sort(static (a, b) =>
            {
                var c = a.Start.CompareTo(b.Start);
                return c != 0 ? c : a.End.CompareTo(b.End);
            });

            var merged = new List<RangeV6>(list.Count) { list[0] };
            for (var i = 1; i < list.Count; i++)
            {
                var last = merged[^1];
                var cur = list[i];
                if (cur.Start <= last.End || (last.End < UInt128.MaxValue && cur.Start == last.End + 1))
                {
                    merged[^1] = new RangeV6(last.Start, cur.End > last.End ? cur.End : last.End);
                }
                else
                {
                    merged.Add(cur);
                }
            }

            return [.. merged];
        }

        internal static RangeV4[] SubtractV4(RangeV4[] includes, RangeV4[] excludes)
        {
            if (includes.Length == 0 || excludes.Length == 0)
            {
                return includes;
            }

            var result = new List<RangeV4>(includes.Length);
            var exIdx = 0;

            foreach (var inc in includes)
            {
                var curStart = inc.Start;
                var incEnd = inc.End;
                var finished = false;

                while (exIdx < excludes.Length && excludes[exIdx].End < curStart)
                {
                    exIdx++;
                }

                var scan = exIdx;
                while (scan < excludes.Length && excludes[scan].Start <= incEnd)
                {
                    var ex = excludes[scan];
                    if (ex.Start > curStart)
                    {
                        result.Add(new RangeV4(curStart, ex.Start - 1));
                    }

                    if (ex.End >= incEnd || ex.End == uint.MaxValue)
                    {
                        finished = true;
                        break;
                    }

                    curStart = ex.End + 1;
                    scan++;
                }

                if (!finished && curStart <= incEnd)
                {
                    result.Add(new RangeV4(curStart, incEnd));
                }
            }

            return result.Count == 0 ? [] : [.. result];
        }

        internal static RangeV6[] SubtractV6(RangeV6[] includes, RangeV6[] excludes)
        {
            if (includes.Length == 0 || excludes.Length == 0)
            {
                return includes;
            }

            var result = new List<RangeV6>(includes.Length);
            var exIdx = 0;

            foreach (var inc in includes)
            {
                var curStart = inc.Start;
                var incEnd = inc.End;
                var finished = false;

                while (exIdx < excludes.Length && excludes[exIdx].End < curStart)
                {
                    exIdx++;
                }

                var scan = exIdx;
                while (scan < excludes.Length && excludes[scan].Start <= incEnd)
                {
                    var ex = excludes[scan];
                    if (ex.Start > curStart)
                    {
                        result.Add(new RangeV6(curStart, ex.Start - 1));
                    }

                    if (ex.End >= incEnd || ex.End == UInt128.MaxValue)
                    {
                        finished = true;
                        break;
                    }

                    curStart = ex.End + 1;
                    scan++;
                }

                if (!finished && curStart <= incEnd)
                {
                    result.Add(new RangeV6(curStart, incEnd));
                }
            }

            return result.Count == 0 ? [] : [.. result];
        }

        internal void AppendTo(List<RangeV4> v4Target, List<RangeV6> v6Target)
        {
            v4Target.AddRange(_v4);
            v6Target.AddRange(_v6);
        }

        internal readonly record struct RangeV4(uint Start, uint End);

        internal readonly record struct RangeV6(UInt128 Start, UInt128 End);
    }

    public sealed class IpRangeSetBuilder
    {
        private readonly List<IpRangeSet.RangeV4> _includeV4 = [];
        private readonly List<IpRangeSet.RangeV6> _includeV6 = [];
        private readonly List<IpRangeSet.RangeV4> _excludeV4 = [];
        private readonly List<IpRangeSet.RangeV6> _excludeV6 = [];

        public bool AddInclude(ReadOnlySpan<char> token)
        {
            if (IpRangeSet.TryParseV4(token, out var v4))
            {
                _includeV4.Add(v4);
                return true;
            }

            if (IpRangeSet.TryParseV6(token, out var v6))
            {
                _includeV6.Add(v6);
                return true;
            }

            return false;
        }

        public bool AddExclude(ReadOnlySpan<char> token)
        {
            if (IpRangeSet.TryParseV4(token, out var v4))
            {
                _excludeV4.Add(v4);
                return true;
            }

            if (IpRangeSet.TryParseV6(token, out var v6))
            {
                _excludeV6.Add(v6);
                return true;
            }

            return false;
        }

        public void MergeFrom(IpRangeSet other, bool exclude = false)
        {
            if (exclude)
            {
                other.AppendTo(_excludeV4, _excludeV6);
            }
            else
            {
                other.AppendTo(_includeV4, _includeV6);
            }
        }

        public IpRangeSet Build()
        {
            var incV4 = IpRangeSet.MergeV4(_includeV4);
            var excV4 = IpRangeSet.MergeV4(_excludeV4);
            var finalV4 = IpRangeSet.SubtractV4(incV4, excV4);

            var incV6 = IpRangeSet.MergeV6(_includeV6);
            var excV6 = IpRangeSet.MergeV6(_excludeV6);
            var finalV6 = IpRangeSet.SubtractV6(incV6, excV6);

            if (finalV4.Length == 0 && finalV6.Length == 0)
            {
                return IpRangeSet.Empty;
            }

            return new IpRangeSet(finalV4, finalV6);
        }
    }
}
