using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Mendako.Dns.Filtering
{
    /// <summary>
    /// Immutable, flattened Structure-of-Arrays (SoA) reverse domain radix trie providing zero-allocation lookups
    /// accelerated by AVX2/SSE2 SIMD child-edge search and compressed single-child radix label tails.
    /// No managed reference pointers live inside the hot lookup arrays so GC scanning overhead is eliminated.
    /// </summary>
    public sealed class FlatDomainTrie : IDomainMatcher
    {
        // Padded tails allow unguarded Vector256<byte> / Vector128<byte> loads in FindChildAscii and radix comparisons.
        private const int SimdBytePadding = 32;
        private const int MaxRadixSegmentLength = 255;

        public static FlatDomainTrie Empty { get; } = new(
            [new TrieNode(0, 0, 0, 0, TrieNodeFlags.None)],
            new byte[SimdBytePadding],
            [],
            [],
            new byte[SimdBytePadding],
            hasNonAscii: false,
            domainCount: 0);

        [Flags]
        private enum TrieNodeFlags : byte
        {
            None = 0,
            Terminal = 1,
            MatchSubdomains = 2,
            AllowTerminal = 4,
            AllowSubdomains = 8,
        }

        private readonly record struct TrieNode(
            int EdgeStart,
            int RadixStart,
            ushort EdgeCount,
            byte RadixLength,
            TrieNodeFlags Flags);

        private readonly record struct BuildEdge(char Key, int ChildIndex);

        private readonly TrieNode[] _nodes;
        private readonly byte[] _asciiEdgeKeys;
        private readonly char[] _unicodeEdgeKeys;
        private readonly int[] _edgeChildren;
        private readonly byte[] _radixBytes;
        private readonly bool _hasNonAscii;

        public int DomainCount { get; }

        public int NodeCount => _nodes.Length;

        public int EdgeCount => _edgeChildren.Length;

        private FlatDomainTrie(
            TrieNode[] nodes,
            byte[] asciiEdgeKeys,
            char[] unicodeEdgeKeys,
            int[] edgeChildren,
            byte[] radixBytes,
            bool hasNonAscii,
            int domainCount)
        {
            _nodes = nodes;
            _asciiEdgeKeys = asciiEdgeKeys;
            _unicodeEdgeKeys = unicodeEdgeKeys;
            _edgeChildren = edgeChildren;
            _radixBytes = radixBytes;
            _hasNonAscii = hasNonAscii;
            DomainCount = domainCount;
        }

        public static FlatDomainTrie Build(IEnumerable<DomainPattern> patterns)
        {
            ArgumentNullException.ThrowIfNull(patterns);

            using var builder = new Builder();
            foreach (var pattern in patterns)
            {
                builder.Add(pattern.Domain, pattern.MatchSubdomains, pattern.IsException);
            }

            return builder.Build();
        }

        public (string[] ExactDomains, string[] SuffixDomains, string[] ExceptionExactDomains, string[] ExceptionSuffixDomains) ExportRules()
        {
            if (_nodes.Length == 0 || DomainCount == 0)
            {
                return ([], [], [], []);
            }

            var exact = new List<string>();
            var suffixes = new List<string>();
            var excExact = new List<string>();
            var excSuffixes = new List<string>();

            var buffer = new char[512];
            var stack = new Stack<(int NodeIdx, int EdgeOffset, int TailWritePos)>();
            stack.Push((0, 0, buffer.Length));

            while (stack.Count > 0)
            {
                var (nodeIdx, edgeOffset, tailPos) = stack.Pop();
                var node = _nodes[nodeIdx];
                if (edgeOffset >= node.EdgeCount)
                {
                    continue;
                }

                // Re-push next sibling edge first (DFS)
                if (edgeOffset + 1 < node.EdgeCount)
                {
                    stack.Push((nodeIdx, edgeOffset + 1, tailPos));
                }

                var edgeIndex = node.EdgeStart + edgeOffset;
                var edgeChar = _hasNonAscii
                    ? _unicodeEdgeKeys[edgeIndex]
                    : (char)_asciiEdgeKeys[edgeIndex];
                var childIdx = _edgeChildren[edgeIndex];
                var childNode = _nodes[childIdx];

                var needed = 1 + childNode.RadixLength;
                var newPos = tailPos - needed;
                if (newPos < 0)
                {
                    var oldTailLen = buffer.Length - tailPos;
                    var grown = new char[Math.Max(buffer.Length * 2, oldTailLen + needed + 128)];
                    Array.Copy(buffer, tailPos, grown, grown.Length - oldTailLen, oldTailLen);
                    tailPos = grown.Length - oldTailLen;
                    buffer = grown;
                    newPos = tailPos - needed;
                }

                // Prepend radix bytes (stored in forward order) + edgeChar to the left of tailPos.
                var writeIdx = tailPos - 1;
                buffer[writeIdx] = edgeChar;
                int radixLen = childNode.RadixLength;
                if (radixLen > 0)
                {
                    var radixStart = childNode.RadixStart;
                    for (var r = radixLen - 1; r >= 0; r--)
                    {
                        buffer[--writeIdx] = (char)_radixBytes[radixStart + r];
                    }
                }

                var flags = childNode.Flags;
                if ((flags & TrieNodeFlags.Terminal) != 0)
                {
                    var domain = new string(buffer.AsSpan(newPos));
                    if ((flags & TrieNodeFlags.MatchSubdomains) != 0)
                    {
                        suffixes.Add(domain);
                    }
                    else
                    {
                        exact.Add(domain);
                    }
                }

                if ((flags & TrieNodeFlags.AllowTerminal) != 0)
                {
                    var domain = new string(buffer.AsSpan(newPos));
                    if ((flags & TrieNodeFlags.AllowSubdomains) != 0)
                    {
                        excSuffixes.Add(domain);
                    }
                    else
                    {
                        excExact.Add(domain);
                    }
                }

                if (childNode.EdgeCount > 0)
                {
                    stack.Push((childIdx, 0, newPos));
                }
            }

            return ([.. exact], [.. suffixes], [.. excExact], [.. excSuffixes]);
        }

        public bool IsMatch(ReadOnlySpan<string> labels)
        {
            if (labels.IsEmpty || _nodes.Length == 0)
            {
                return false;
            }

            // Fall back to span path only for degenerate labels containing dots or empties.
            for (var i = 0; i < labels.Length; i++)
            {
                var lbl = labels[i];
                if (lbl.Length == 0 || lbl.Contains('.', StringComparison.Ordinal))
                {
                    return IsMatch(string.Join('.', labels.ToArray()).AsSpan());
                }
            }

            var matched = false;
            var nodeIdx = 0;
            for (var l = labels.Length - 1; l >= 0; l--)
            {
                if (!StepLabelChars(labels[l], ref nodeIdx))
                {
                    return matched;
                }

                var flags = _nodes[nodeIdx].Flags;
                if (l == 0)
                {
                    return EvaluateTerminal(flags, matched);
                }

                matched = UpdateSubdomainMatch(flags, matched);
                nodeIdx = FindChildChar(nodeIdx, '.');
                if (nodeIdx < 0)
                {
                    return matched;
                }
            }

            return matched;
        }

        /// <summary>
        /// Matches the DNS wire QNAME directly inside a raw DNS query packet starting at byte offset 12,
        /// avoiding <see cref="ARSoft.Tools.Net.DomainName"/> and string traversal. Returns <see langword="false"/>
        /// only if the wire QNAME uses compression pointers, non-ASCII bytes, or is malformed.
        /// </summary>
        [SkipLocalsInit]
        public bool TryMatchWirePacket(ReadOnlySpan<byte> wirePacket, out bool matched)
        {
            matched = false;
            if (wirePacket.Length < 17)
            {
                return false;
            }

            if (_nodes.Length == 0)
            {
                return true;
            }

            Span<ushort> labelStarts = stackalloc ushort[128];
            var pos = 12;
            var labelCount = 0;
            while ((uint)pos < (uint)wirePacket.Length)
            {
                int len = wirePacket[pos];
                if (len == 0)
                {
                    if (labelCount == 0)
                    {
                        return true;
                    }

                    return MatchWireLabels(wirePacket, labelStarts[..labelCount], out matched);
                }

                if ((len & 0xC0) != 0 || pos + 1 + len >= wirePacket.Length || labelCount >= 128)
                {
                    return false;
                }

                labelStarts[labelCount++] = (ushort)pos;
                pos += 1 + len;
            }

            return false;
        }

        private bool MatchWireLabels(ReadOnlySpan<byte> wirePacket, ReadOnlySpan<ushort> labelStarts, out bool matched)
        {
            matched = false;
            var nodeIdx = 0;
            for (var l = labelStarts.Length - 1; l >= 0; l--)
            {
                var start = labelStarts[l];
                int len = wirePacket[start];
                var step = StepLabelWireBytes(wirePacket.Slice(start + 1, len), ref nodeIdx);
                if (step < 0)
                {
                    return false;
                }

                if (step == 0)
                {
                    return true;
                }

                var flags = _nodes[nodeIdx].Flags;
                if (l == 0)
                {
                    matched = EvaluateTerminal(flags, matched);
                    return true;
                }

                matched = UpdateSubdomainMatch(flags, matched);
                nodeIdx = FindChildAsciiByte(nodeIdx, (byte)'.');
                if (nodeIdx < 0)
                {
                    return true;
                }
            }

            return true;
        }

        private bool StepLabelChars(ReadOnlySpan<char> label, ref int nodeIdx)
        {
            var i = label.Length - 1;
            while (i >= 0)
            {
                var ch = AsciiToLower(label[i]);
                var nextIdx = FindChildChar(nodeIdx, ch);
                if (nextIdx < 0)
                {
                    return false;
                }

                nodeIdx = nextIdx;
                var nextNode = _nodes[nodeIdx];
                int radixLen = nextNode.RadixLength;
                if (radixLen > 0)
                {
                    if (i < radixLen || !MatchesRadixChars(label.Slice(i - radixLen, radixLen), nextNode.RadixStart))
                    {
                        return false;
                    }

                    i -= radixLen;
                }

                i--;
            }

            return true;
        }

        private int StepLabelWireBytes(ReadOnlySpan<byte> labelBytes, ref int nodeIdx)
        {
            var i = labelBytes.Length - 1;
            while (i >= 0)
            {
                var b = labelBytes[i];
                if ((b & 0x80) != 0)
                {
                    return -1;
                }

                var lowerByte = AsciiByteToLower(b);
                var nextIdx = FindChildAsciiByte(nodeIdx, lowerByte);
                if (nextIdx < 0)
                {
                    return 0;
                }

                nodeIdx = nextIdx;
                var nextNode = _nodes[nodeIdx];
                int radixLen = nextNode.RadixLength;
                if (radixLen > 0)
                {
                    if (i < radixLen)
                    {
                        return 0;
                    }

                    if (!TryMatchRadixWireBytes(labelBytes.Slice(i - radixLen, radixLen), nextNode.RadixStart, out var nonAscii))
                    {
                        return nonAscii ? -1 : 0;
                    }

                    i -= radixLen;
                }

                i--;
            }

            return 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool UpdateSubdomainMatch(TrieNodeFlags flags, bool matched) =>
            ((flags & TrieNodeFlags.AllowSubdomains) == 0)
            & (((flags & TrieNodeFlags.MatchSubdomains) != 0) | matched);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool EvaluateTerminal(TrieNodeFlags flags, bool matched) =>
            ((flags & TrieNodeFlags.AllowTerminal) == 0)
            & (((flags & TrieNodeFlags.Terminal) != 0) | matched);

        public bool IsMatch(ReadOnlySpan<char> domain)
        {
            var span = domain.Trim('.');
            if (span.IsEmpty || _nodes.Length == 0)
            {
                return false;
            }

            var matched = false;
            var nodeIdx = 0;
            var i = span.Length - 1;
            while (i >= 0)
            {
                var ch = AsciiToLower(span[i]);
                var nextIdx = FindChildChar(nodeIdx, ch);
                if (nextIdx < 0)
                {
                    return matched;
                }

                nodeIdx = nextIdx;
                var nextNode = _nodes[nodeIdx];
                int radixLen = nextNode.RadixLength;
                if (radixLen > 0)
                {
                    if (i < radixLen || !MatchesRadixChars(span.Slice(i - radixLen, radixLen), nextNode.RadixStart))
                    {
                        return matched;
                    }

                    i -= radixLen;
                }

                var flags = nextNode.Flags;
                if (i == 0)
                {
                    return EvaluateTerminal(flags, matched);
                }

                if (span[i - 1] == '.')
                {
                    matched = UpdateSubdomainMatch(flags, matched);
                }

                i--;
            }

            return matched;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int FindChildChar(int nodeIdx, char key)
        {
            if (!_hasNonAscii)
            {
                return key <= 0x7F
                    ? FindChildAsciiByte(nodeIdx, (byte)key)
                    : -1;
            }

            return FindChildUnicode(nodeIdx, key);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int FindChildAsciiByte(int nodeIdx, byte key)
        {
            if (_hasNonAscii)
            {
                return FindChildUnicode(nodeIdx, (char)key);
            }

            var node = _nodes[nodeIdx];
            var count = (int)node.EdgeCount;
            if (count == 0)
            {
                return -1;
            }

            var start = node.EdgeStart;
            ref var keysRef = ref MemoryMarshal.GetArrayDataReference(_asciiEdgeKeys);
            if (count == 1)
            {
                return Unsafe.Add(ref keysRef, start) == key
                    ? _edgeChildren[start]
                    : -1;
            }

            if (Vector128.IsHardwareAccelerated)
            {
                if (count <= 16)
                {
                    var vec = Vector128.LoadUnsafe(ref keysRef, (nuint)start);
                    var eq = Vector128.Equals(vec, Vector128.Create(key));
                    var mask = eq.ExtractMostSignificantBits() & ((1u << count) - 1);
                    return mask == 0
                        ? -1
                        : _edgeChildren[start + BitOperations.TrailingZeroCount(mask)];
                }

                if (Vector256.IsHardwareAccelerated)
                {
                    var keyVec = Vector256.Create(key);
                    if (count <= 32)
                    {
                        var vec = Vector256.LoadUnsafe(ref keysRef, (nuint)start);
                        var validMask = count == 32 ? uint.MaxValue : (1u << count) - 1;
                        var mask = Vector256.Equals(vec, keyVec).ExtractMostSignificantBits() & validMask;
                        return mask == 0
                            ? -1
                            : _edgeChildren[start + BitOperations.TrailingZeroCount(mask)];
                    }

                    var offset = 0;
                    while (offset + 32 <= count)
                    {
                        var vec = Vector256.LoadUnsafe(ref keysRef, (nuint)(start + offset));
                        var mask = Vector256.Equals(vec, keyVec).ExtractMostSignificantBits();
                        if (mask != 0)
                        {
                            return _edgeChildren[start + offset + BitOperations.TrailingZeroCount(mask)];
                        }

                        offset += 32;
                    }

                    var remaining = count - offset;
                    if (remaining > 0)
                    {
                        var vec = Vector256.LoadUnsafe(ref keysRef, (nuint)(start + offset));
                        var mask = Vector256.Equals(vec, keyVec).ExtractMostSignificantBits() & ((1u << remaining) - 1);
                        if (mask != 0)
                        {
                            return _edgeChildren[start + offset + BitOperations.TrailingZeroCount(mask)];
                        }
                    }

                    return -1;
                }
            }

            var lo = start;
            var hi = start + count - 1;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                var midKey = _asciiEdgeKeys[mid];
                if (midKey == key)
                {
                    return _edgeChildren[mid];
                }

                if (midKey < key)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return -1;
        }

        private int FindChildUnicode(int nodeIdx, char key)
        {
            var node = _nodes[nodeIdx];
            var count = (int)node.EdgeCount;
            if (count == 0)
            {
                return -1;
            }

            var start = node.EdgeStart;
            if (count <= 8)
            {
                var end = start + count;
                for (var i = start; i < end; i++)
                {
                    var edgeKey = _unicodeEdgeKeys[i];
                    if (edgeKey == key)
                    {
                        return _edgeChildren[i];
                    }

                    if (edgeKey > key)
                    {
                        return -1;
                    }
                }

                return -1;
            }

            var lo = start;
            var hi = start + count - 1;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                var midKey = _unicodeEdgeKeys[mid];
                if (midKey == key)
                {
                    return _edgeChildren[mid];
                }

                if (midKey < key)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return -1;
        }

        private bool TryMatchRadixWireBytes(ReadOnlySpan<byte> input, int radixStart, out bool nonAscii)
        {
            nonAscii = false;
            var len = input.Length;
            ref var src = ref MemoryMarshal.GetReference(input);
            ref var dst = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_radixBytes), radixStart);

            if (len >= 32 && Vector256.IsHardwareAccelerated)
            {
                var vecA = Vector256.Create((byte)'A');
                var vecSpan = Vector256.Create((byte)('Z' - 'A'));
                var vecLower = Vector256.Create((byte)0x20);
                var offset = 0;

                while (offset + 32 <= len)
                {
                    var v = Vector256.LoadUnsafe(ref src, (nuint)offset);
                    if (v.ExtractMostSignificantBits() != 0)
                    {
                        nonAscii = true;
                        return false;
                    }

                    var isUpper = Vector256.LessThanOrEqual(v - vecA, vecSpan);
                    var lowered = v | (isUpper & vecLower);
                    var target = Vector256.LoadUnsafe(ref dst, (nuint)offset);
                    if (Vector256.Equals(lowered, target).ExtractMostSignificantBits() != uint.MaxValue)
                    {
                        return false;
                    }

                    offset += 32;
                }

                if (offset < len)
                {
                    var tailOffset = (nuint)(len - 32);
                    var v = Vector256.LoadUnsafe(ref src, tailOffset);
                    if (v.ExtractMostSignificantBits() != 0)
                    {
                        nonAscii = true;
                        return false;
                    }

                    var isUpper = Vector256.LessThanOrEqual(v - vecA, vecSpan);
                    var lowered = v | (isUpper & vecLower);
                    var target = Vector256.LoadUnsafe(ref dst, tailOffset);
                    if (Vector256.Equals(lowered, target).ExtractMostSignificantBits() != uint.MaxValue)
                    {
                        return false;
                    }
                }

                return true;
            }

            if (len >= 16 && Vector128.IsHardwareAccelerated)
            {
                var vecA = Vector128.Create((byte)'A');
                var vecSpan = Vector128.Create((byte)('Z' - 'A'));
                var vecLower = Vector128.Create((byte)0x20);

                var v0 = Vector128.LoadUnsafe(ref src);
                if (v0.ExtractMostSignificantBits() != 0)
                {
                    nonAscii = true;
                    return false;
                }

                var lowered0 = v0 | (Vector128.LessThanOrEqual(v0 - vecA, vecSpan) & vecLower);
                if (Vector128.Equals(lowered0, Vector128.LoadUnsafe(ref dst)).ExtractMostSignificantBits() != 0xFFFFu)
                {
                    return false;
                }

                if (len > 16)
                {
                    var tailOffset = (nuint)(len - 16);
                    var v1 = Vector128.LoadUnsafe(ref src, tailOffset);
                    if (v1.ExtractMostSignificantBits() != 0)
                    {
                        nonAscii = true;
                        return false;
                    }

                    var lowered1 = v1 | (Vector128.LessThanOrEqual(v1 - vecA, vecSpan) & vecLower);
                    if (Vector128.Equals(lowered1, Vector128.LoadUnsafe(ref dst, tailOffset)).ExtractMostSignificantBits() != 0xFFFFu)
                    {
                        return false;
                    }
                }

                return true;
            }

            if (len >= 8)
            {
                if (!TryMatchSwarUInt64(ref src, ref dst, 0, out nonAscii))
                {
                    return false;
                }

                return len == 8 || TryMatchSwarUInt64(ref src, ref dst, len - 8, out nonAscii);
            }

            if (len >= 4)
            {
                if (!TryMatchSwarUInt32(ref src, ref dst, 0, out nonAscii))
                {
                    return false;
                }

                return len == 4 || TryMatchSwarUInt32(ref src, ref dst, len - 4, out nonAscii);
            }

            for (var k = 0; k < len; k++)
            {
                var b = Unsafe.Add(ref src, k);
                if ((b & 0x80) != 0)
                {
                    nonAscii = true;
                    return false;
                }

                if (AsciiByteToLower(b) != Unsafe.Add(ref dst, k))
                {
                    return false;
                }
            }

            return true;
        }

        private bool MatchesRadixChars(ReadOnlySpan<char> input, int radixStart)
        {
            var len = input.Length;
            ref var src = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(input));
            ref var dst = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_radixBytes), radixStart);

            if (len >= 16 && Vector256.IsHardwareAccelerated)
            {
                var vecA = Vector256.Create((ushort)'A');
                var vecSpan = Vector256.Create((ushort)('Z' - 'A'));
                var vecLower = Vector256.Create((ushort)0x20);
                var offset = 0;

                while (offset + 16 <= len)
                {
                    var v = Vector256.LoadUnsafe(ref src, (nuint)offset);
                    var lowered = v | (Vector256.LessThanOrEqual(v - vecA, vecSpan) & vecLower);
                    var (dstLo, dstHi) = Vector128.Widen(Vector128.LoadUnsafe(ref dst, (nuint)offset));
                    if (lowered != Vector256.Create(dstLo, dstHi))
                    {
                        return false;
                    }

                    offset += 16;
                }

                if (offset < len)
                {
                    var tailOffset = (nuint)(len - 16);
                    var v = Vector256.LoadUnsafe(ref src, tailOffset);
                    var lowered = v | (Vector256.LessThanOrEqual(v - vecA, vecSpan) & vecLower);
                    var (dstLo, dstHi) = Vector128.Widen(Vector128.LoadUnsafe(ref dst, tailOffset));
                    if (lowered != Vector256.Create(dstLo, dstHi))
                    {
                        return false;
                    }
                }

                return true;
            }

            if (len >= 8 && Vector128.IsHardwareAccelerated)
            {
                var vecA = Vector128.Create((ushort)'A');
                var vecSpan = Vector128.Create((ushort)('Z' - 'A'));
                var vecLower = Vector128.Create((ushort)0x20);

                var v0 = Vector128.LoadUnsafe(ref src);
                var lowered0 = v0 | (Vector128.LessThanOrEqual(v0 - vecA, vecSpan) & vecLower);
                var (tLo0, tHi0) = Vector64.Widen(Vector64.LoadUnsafe(ref dst));
                if (lowered0 != Vector128.Create(tLo0, tHi0))
                {
                    return false;
                }

                if (len > 8)
                {
                    var tailOffset = (nuint)(len - 8);
                    var v1 = Vector128.LoadUnsafe(ref src, tailOffset);
                    var lowered1 = v1 | (Vector128.LessThanOrEqual(v1 - vecA, vecSpan) & vecLower);
                    var (tLo1, tHi1) = Vector64.Widen(Vector64.LoadUnsafe(ref dst, tailOffset));
                    if (lowered1 != Vector128.Create(tLo1, tHi1))
                    {
                        return false;
                    }
                }

                return true;
            }

            for (var k = 0; k < len; k++)
            {
                if (AsciiToLower((char)Unsafe.Add(ref src, k)) != Unsafe.Add(ref dst, k))
                {
                    return false;
                }
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryMatchSwarUInt64(ref byte src, ref byte dst, int offset, out bool nonAscii)
        {
            var x = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, offset));
            if ((x & 0x8080808080808080UL) != 0)
            {
                nonAscii = true;
                return false;
            }

            nonAscii = false;
            // 7-bit SWAR A..Z range check: (b + 0x3F) flips bit 7 at >= 'A', (b + 0x25) flips bit 7 at > 'Z'; zero carry since b <= 127.
            var upperMask = ((x + 0x3F3F3F3F3F3F3F3FUL) ^ (x + 0x2525252525252525UL)) & 0x8080808080808080UL;
            var lowered = x | (upperMask >> 2);
            return lowered == Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref dst, offset));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryMatchSwarUInt32(ref byte src, ref byte dst, int offset, out bool nonAscii)
        {
            var x = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, offset));
            if ((x & 0x80808080U) != 0)
            {
                nonAscii = true;
                return false;
            }

            nonAscii = false;
            var upperMask = ((x + 0x3F3F3F3FU) ^ (x + 0x25252525U)) & 0x80808080U;
            var lowered = x | (upperMask >> 2);
            return lowered == Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dst, offset));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static char AsciiToLower(char c)
        {
            return (uint)(c - 'A') <= ('Z' - 'A') ? (char)(c | 0x20) : c;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte AsciiByteToLower(byte b)
        {
            return (uint)(b - 'A') <= ('Z' - 'A') ? (byte)(b | 0x20) : b;
        }

        /// <summary>
        /// Streaming, zero-GC-pointer builder backed by <see cref="ArrayPool{T}"/> SOH chunks.
        /// Eliminates per-node heap list allocations and LOH resizing spikes during large blocklist compilation.
        /// </summary>
        public sealed class Builder : IDisposable
        {
            private const int NodeChunkShift = 12; // 4096 * 8B = 32 KB (SOH)
            private const int NodeChunkSize = 1 << NodeChunkShift;
            private const int NodeChunkMask = NodeChunkSize - 1;

            private const int EdgeChunkShift = 12; // 4096 * 12B = 48 KB (SOH)
            private const int EdgeChunkSize = 1 << EdgeChunkShift;
            private const int EdgeChunkMask = EdgeChunkSize - 1;

            [StructLayout(LayoutKind.Sequential)]
            private struct ArenaNode
            {
                public int FirstEdge;
                public TrieNodeFlags Flags;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct ArenaEdge
            {
                public int ChildIndex;
                public int NextEdge;
                public char Key;
            }

            private readonly record struct BfsQueueItem(int DstNodeIdx, int SrcBuilderIdx, int RadixStart, byte RadixLen);

            private readonly List<ArenaNode[]> _nodeChunks = [];
            private readonly List<ArenaEdge[]> _edgeChunks = [];
            private int _nodeCount;
            private int _edgeCount;
            private int _domainCount;
            private bool _hasNonAscii;
            private BuildEdge[] _edgeScratch = new BuildEdge[128];
            private bool _disposed;

            public Builder()
            {
                AllocRootNode();
            }

            public void Reset()
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _nodeCount = 0;
                _edgeCount = 0;
                _domainCount = 0;
                _hasNonAscii = false;
                AllocRootNode();
            }

            public void Add(ReadOnlySpan<char> domain, bool matchSubdomains, bool isException)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                var span = domain.Trim().Trim('.');
                if (span.IsEmpty)
                {
                    return;
                }

                var nodeIdx = 0;
                for (var i = span.Length - 1; i >= 0; i--)
                {
                    var ch = AsciiToLower(span[i]);
                    if (ch > 0x7F)
                    {
                        _hasNonAscii = true;
                    }

                    ref var node = ref GetNodeRef(nodeIdx);
                    var edgeIdx = node.FirstEdge;
                    var childIdx = -1;
                    while (edgeIdx >= 0)
                    {
                        ref readonly var edge = ref GetEdgeRef(edgeIdx);
                        if (edge.Key == ch)
                        {
                            childIdx = edge.ChildIndex;
                            break;
                        }

                        edgeIdx = edge.NextEdge;
                    }

                    if (childIdx < 0)
                    {
                        childIdx = AllocNode();
                        ref var parentNode = ref GetNodeRef(nodeIdx);
                        var newEdgeIdx = AllocEdge(ch, childIdx, parentNode.FirstEdge);
                        parentNode.FirstEdge = newEdgeIdx;
                    }

                    nodeIdx = childIdx;
                }

                ref var terminalNode = ref GetNodeRef(nodeIdx);
                var isNewTerminal = (terminalNode.Flags & (TrieNodeFlags.Terminal | TrieNodeFlags.AllowTerminal)) == 0;
                if (isNewTerminal)
                {
                    _domainCount++;
                }

                if (isException)
                {
                    terminalNode.Flags |= TrieNodeFlags.AllowTerminal;
                    if (matchSubdomains)
                    {
                        terminalNode.Flags |= TrieNodeFlags.AllowSubdomains;
                    }
                }
                else
                {
                    terminalNode.Flags |= TrieNodeFlags.Terminal;
                    if (matchSubdomains)
                    {
                        terminalNode.Flags |= TrieNodeFlags.MatchSubdomains;
                    }
                }
            }

            public FlatDomainTrie Build()
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_domainCount == 0)
                {
                    return Empty;
                }

                using var nodesOut = new PooledChunkList<TrieNode>(4096);
                using var edgeChildrenOut = new PooledChunkList<int>(8192);
                using var asciiKeysOut = new PooledChunkList<byte>(_hasNonAscii ? 16 : 16384);
                using var unicodeKeysOut = new PooledChunkList<char>(_hasNonAscii ? 8192 : 16);
                using var radixOut = new PooledChunkList<byte>(16384);
                using var queue = new PooledChunkQueue<BfsQueueItem>(4096);

                nodesOut.Add(default);
                queue.Enqueue(new BfsQueueItem(0, 0, 0, 0));
                Span<byte> chainBuffer = stackalloc byte[MaxRadixSegmentLength];

                while (queue.TryDequeue(out var item))
                {
                    ref readonly var srcNode = ref GetNodeRef(item.SrcBuilderIdx);
                    var edgeStart = edgeChildrenOut.Count;

                    var edgeCount = 0;
                    var eIdx = srcNode.FirstEdge;
                    while (eIdx >= 0)
                    {
                        ref readonly var edge = ref GetEdgeRef(eIdx);
                        if (edgeCount == _edgeScratch.Length)
                        {
                            Array.Resize(ref _edgeScratch, _edgeScratch.Length * 2);
                        }

                        _edgeScratch[edgeCount++] = new BuildEdge(edge.Key, edge.ChildIndex);
                        eIdx = edge.NextEdge;
                    }

                    if (edgeCount > 1)
                    {
                        Array.Sort(_edgeScratch, 0, edgeCount, BuildEdgeComparer.Instance);
                    }

                    for (var i = 0; i < edgeCount; i++)
                    {
                        var edge = _edgeScratch[i];
                        var currBuilderIdx = edge.ChildIndex;
                        var chainLen = 0;

                        while (edge.Key != '.' && edge.Key <= 0x7F && chainLen < MaxRadixSegmentLength)
                        {
                            ref readonly var currNode = ref GetNodeRef(currBuilderIdx);
                            if (currNode.Flags != TrieNodeFlags.None || currNode.FirstEdge < 0)
                            {
                                break;
                            }

                            ref readonly var onlyEdge = ref GetEdgeRef(currNode.FirstEdge);
                            if (onlyEdge.NextEdge >= 0 || onlyEdge.Key == '.' || onlyEdge.Key > 0x7F)
                            {
                                break;
                            }

                            chainBuffer[chainLen++] = (byte)onlyEdge.Key;
                            currBuilderIdx = onlyEdge.ChildIndex;
                        }

                        var childRadixStart = 0;
                        if (chainLen > 0)
                        {
                            childRadixStart = radixOut.Count;
                            for (var r = chainLen - 1; r >= 0; r--)
                            {
                                radixOut.Add(chainBuffer[r]);
                            }
                        }

                        var childDstIdx = nodesOut.Count;
                        nodesOut.Add(default);

                        if (_hasNonAscii)
                        {
                            unicodeKeysOut.Add(edge.Key);
                        }
                        else
                        {
                            asciiKeysOut.Add((byte)edge.Key);
                        }

                        edgeChildrenOut.Add(childDstIdx);
                        queue.Enqueue(new BfsQueueItem(childDstIdx, currBuilderIdx, childRadixStart, (byte)chainLen));
                    }

                    nodesOut[item.DstNodeIdx] = new TrieNode(edgeStart, item.RadixStart, (ushort)edgeCount, item.RadixLen, srcNode.Flags);
                }

                // Release BFS queue before allocating final output arrays.
                queue.Dispose();

                var finalNodes = nodesOut.ToArray(padding: 0);
                var finalEdgeChildren = edgeChildrenOut.ToArray(padding: 0);
                var finalRadix = radixOut.ToArray(padding: SimdBytePadding);

                byte[] asciiKeys;
                char[] unicodeKeys;
                if (_hasNonAscii)
                {
                    asciiKeys = [];
                    unicodeKeys = unicodeKeysOut.ToArray(padding: 0);
                }
                else
                {
                    asciiKeys = asciiKeysOut.ToArray(padding: SimdBytePadding);
                    unicodeKeys = [];
                }

                return new FlatDomainTrie(
                    finalNodes,
                    asciiKeys,
                    unicodeKeys,
                    finalEdgeChildren,
                    finalRadix,
                    _hasNonAscii,
                    _domainCount);
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                for (var i = 0; i < _nodeChunks.Count; i++)
                {
                    ArrayPool<ArenaNode>.Shared.Return(_nodeChunks[i]);
                }
                _nodeChunks.Clear();

                for (var i = 0; i < _edgeChunks.Count; i++)
                {
                    ArrayPool<ArenaEdge>.Shared.Return(_edgeChunks[i]);
                }
                _edgeChunks.Clear();
            }

            private void AllocRootNode()
            {
                var idx = AllocNode();
                if (idx != 0)
                {
                    throw new InvalidOperationException("Root node index must be zero.");
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private int AllocNode()
            {
                var idx = _nodeCount++;
                var chunkIdx = idx >> NodeChunkShift;
                if (chunkIdx >= _nodeChunks.Count)
                {
                    _nodeChunks.Add(ArrayPool<ArenaNode>.Shared.Rent(NodeChunkSize));
                }

                ref var slot = ref _nodeChunks[chunkIdx][idx & NodeChunkMask];
                slot.FirstEdge = -1;
                slot.Flags = TrieNodeFlags.None;
                return idx;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private int AllocEdge(char key, int childIndex, int nextEdge)
            {
                var idx = _edgeCount++;
                var chunkIdx = idx >> EdgeChunkShift;
                if (chunkIdx >= _edgeChunks.Count)
                {
                    _edgeChunks.Add(ArrayPool<ArenaEdge>.Shared.Rent(EdgeChunkSize));
                }

                ref var slot = ref _edgeChunks[chunkIdx][idx & EdgeChunkMask];
                slot.Key = key;
                slot.ChildIndex = childIndex;
                slot.NextEdge = nextEdge;
                return idx;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private ref ArenaNode GetNodeRef(int index) =>
                ref _nodeChunks[index >> NodeChunkShift][index & NodeChunkMask];

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private ref ArenaEdge GetEdgeRef(int index) =>
                ref _edgeChunks[index >> EdgeChunkShift][index & EdgeChunkMask];

            private sealed class BuildEdgeComparer : IComparer<BuildEdge>
            {
                public static readonly BuildEdgeComparer Instance = new();

                public int Compare(BuildEdge x, BuildEdge y) => x.Key.CompareTo(y.Key);
            }
        }

        private sealed class PooledChunkList<T>(int chunkSize) : IDisposable
        {
            private readonly List<T[]> _chunks = [];
            private int _count;
            private bool _disposed;

            public int Count => _count;

            public T this[int index]
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _chunks[index / chunkSize][index % chunkSize];
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                set => _chunks[index / chunkSize][index % chunkSize] = value;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(T item)
            {
                var idx = _count++;
                var chunkIdx = idx / chunkSize;
                if (chunkIdx >= _chunks.Count)
                {
                    _chunks.Add(ArrayPool<T>.Shared.Rent(chunkSize));
                }

                _chunks[chunkIdx][idx % chunkSize] = item;
            }

            public T[] ToArray(int padding)
            {
                if (_count == 0 && padding == 0)
                {
                    return [];
                }

                var result = new T[_count + padding];
                var remaining = _count;
                var dstOffset = 0;
                for (var c = 0; c < _chunks.Count && remaining > 0; c++)
                {
                    var take = Math.Min(chunkSize, remaining);
                    Array.Copy(_chunks[c], 0, result, dstOffset, take);
                    dstOffset += take;
                    remaining -= take;
                }

                return result;
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                for (var i = 0; i < _chunks.Count; i++)
                {
                    ArrayPool<T>.Shared.Return(_chunks[i]);
                }

                _chunks.Clear();
            }
        }

        private sealed class PooledChunkQueue<T>(int chunkSize) : IDisposable
        {
            private readonly Queue<T[]> _chunks = new();
            private T[]? _headChunk;
            private int _headOffset;
            private T[]? _tailChunk;
            private int _tailOffset;
            private int _count;
            private bool _disposed;

            public void Enqueue(T item)
            {
                if (_tailChunk is null || _tailOffset >= chunkSize)
                {
                    var next = ArrayPool<T>.Shared.Rent(chunkSize);
                    if (_headChunk is null)
                    {
                        _headChunk = next;
                        _headOffset = 0;
                    }
                    else
                    {
                        _chunks.Enqueue(next);
                    }

                    _tailChunk = next;
                    _tailOffset = 0;
                }

                _tailChunk[_tailOffset++] = item;
                _count++;
            }

            public bool TryDequeue(out T item)
            {
                if (_count == 0 || _headChunk is null)
                {
                    item = default!;
                    return false;
                }

                item = _headChunk[_headOffset++];
                _count--;

                if (_headOffset >= chunkSize && _chunks.Count > 0)
                {
                    ArrayPool<T>.Shared.Return(_headChunk);
                    _headChunk = _chunks.Dequeue();
                    _headOffset = 0;
                }
                else if (_count == 0)
                {
                    _headOffset = 0;
                    _tailOffset = 0;
                }

                return true;
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (_headChunk is not null)
                {
                    ArrayPool<T>.Shared.Return(_headChunk);
                    _headChunk = null;
                }

                while (_chunks.Count > 0)
                {
                    ArrayPool<T>.Shared.Return(_chunks.Dequeue());
                }

                _tailChunk = null;
            }
        }
    }
}
