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

            var builders = new List<BuildNode> { new() };
            var domainCount = 0;
            var hasNonAscii = false;

            foreach (var pattern in patterns)
            {
                var span = pattern.Domain.AsSpan().Trim().Trim('.');
                if (span.IsEmpty)
                {
                    continue;
                }

                var nodeIdx = 0;
                for (var i = span.Length - 1; i >= 0; i--)
                {
                    var ch = AsciiToLower(span[i]);
                    if (ch > 0x7F)
                    {
                        hasNonAscii = true;
                    }

                    var current = builders[nodeIdx];
                    var childIdx = current.FindChild(ch);
                    if (childIdx < 0)
                    {
                        childIdx = builders.Count;
                        builders.Add(new BuildNode());
                        current.AddChild(ch, childIdx);
                        builders[nodeIdx] = current;
                    }

                    nodeIdx = childIdx;
                }

                var terminalNode = builders[nodeIdx];
                var isNewTerminal = (terminalNode.Flags & (TrieNodeFlags.Terminal | TrieNodeFlags.AllowTerminal)) == 0;
                if (isNewTerminal)
                {
                    domainCount++;
                }

                if (pattern.IsException)
                {
                    terminalNode.Flags |= TrieNodeFlags.AllowTerminal;
                    if (pattern.MatchSubdomains)
                    {
                        terminalNode.Flags |= TrieNodeFlags.AllowSubdomains;
                    }
                }
                else
                {
                    terminalNode.Flags |= TrieNodeFlags.Terminal;
                    if (pattern.MatchSubdomains)
                    {
                        terminalNode.Flags |= TrieNodeFlags.MatchSubdomains;
                    }
                }

                builders[nodeIdx] = terminalNode;
            }

            if (domainCount == 0)
            {
                return Empty;
            }

            var nodes = new List<TrieNode>(Math.Max(16, builders.Count / 2))
            {
                default,
            };
            var edgeChildrenList = new List<int>(Math.Max(16, builders.Count / 2));
            var asciiKeyList = hasNonAscii ? null : new List<byte>(Math.Max(16, builders.Count / 2));
            var unicodeKeyList = hasNonAscii ? new List<char>(Math.Max(16, builders.Count / 2)) : null;
            var radixList = new List<byte>(Math.Max(32, builders.Count / 2));
            Span<byte> chainBuffer = stackalloc byte[MaxRadixSegmentLength];

            var queue = new Queue<(int DstNodeIdx, int SrcBuilderIdx, int RadixStart, byte RadixLen)>();
            queue.Enqueue((0, 0, 0, 0));

            while (queue.Count > 0)
            {
                var (dstNodeIdx, srcBuilderIdx, radixStart, radixLen) = queue.Dequeue();
                var builder = builders[srcBuilderIdx];
                var edgeStart = edgeChildrenList.Count;
                var edgeCount = builder.EdgeCount;

                if (edgeCount > 0)
                {
                    builder.SortEdges();
                    for (var i = 0; i < edgeCount; i++)
                    {
                        var edge = builder.GetEdge(i);
                        var currBuilderIdx = edge.ChildIndex;
                        var chainLen = 0;

                        // Compress single-child non-dot ASCII chains inside a label into a forward radix tail
                        // so label matching runs as one SIMD/SWAR compare without changing terminal/subdomain semantics.
                        while (edge.Key != '.'
                            && edge.Key <= 0x7F
                            && builders[currBuilderIdx].Flags == TrieNodeFlags.None
                            && builders[currBuilderIdx].EdgeCount == 1
                            && chainLen < MaxRadixSegmentLength)
                        {
                            var nextEdge = builders[currBuilderIdx].GetSingleEdge();
                            if (nextEdge.Key == '.' || nextEdge.Key > 0x7F)
                            {
                                break;
                            }

                            chainBuffer[chainLen++] = (byte)nextEdge.Key;
                            currBuilderIdx = nextEdge.ChildIndex;
                        }

                        var childRadixStart = 0;
                        if (chainLen > 0)
                        {
                            childRadixStart = radixList.Count;
                            for (var r = chainLen - 1; r >= 0; r--)
                            {
                                radixList.Add(chainBuffer[r]);
                            }
                        }

                        var childDstIdx = nodes.Count;
                        nodes.Add(default);

                        if (hasNonAscii)
                        {
                            unicodeKeyList!.Add(edge.Key);
                        }
                        else
                        {
                            asciiKeyList!.Add((byte)edge.Key);
                        }

                        edgeChildrenList.Add(childDstIdx);
                        queue.Enqueue((childDstIdx, currBuilderIdx, childRadixStart, (byte)chainLen));
                    }
                }

                nodes[dstNodeIdx] = new TrieNode(edgeStart, radixStart, (ushort)edgeCount, radixLen, builder.Flags);
            }

            var paddedRadix = new byte[radixList.Count + SimdBytePadding];
            radixList.CopyTo(paddedRadix);

            byte[] asciiKeys;
            char[] unicodeKeys;
            if (hasNonAscii)
            {
                asciiKeys = [];
                unicodeKeys = new char[unicodeKeyList!.Count];
                unicodeKeyList.CopyTo(unicodeKeys);
            }
            else
            {
                asciiKeys = new byte[asciiKeyList!.Count + SimdBytePadding];
                asciiKeyList.CopyTo(asciiKeys);
                unicodeKeys = [];
            }

            return new FlatDomainTrie(
                nodes.ToArray(),
                asciiKeys,
                unicodeKeys,
                edgeChildrenList.ToArray(),
                paddedRadix,
                hasNonAscii,
                domainCount);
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

        private struct BuildNode
        {
            private List<BuildEdge>? _edges;

            public TrieNodeFlags Flags;

            public readonly int EdgeCount => _edges?.Count ?? 0;

            public readonly int FindChild(char ch)
            {
                if (_edges is null)
                {
                    return -1;
                }

                for (var i = 0; i < _edges.Count; i++)
                {
                    if (_edges[i].Key == ch)
                    {
                        return _edges[i].ChildIndex;
                    }
                }

                return -1;
            }

            public void AddChild(char ch, int childIndex)
            {
                _edges ??= new List<BuildEdge>(2);
                _edges.Add(new BuildEdge(ch, childIndex));
            }

            public readonly void SortEdges()
            {
                if (_edges is { Count: > 1 })
                {
                    _edges.Sort(static (a, b) => a.Key.CompareTo(b.Key));
                }
            }

            public readonly BuildEdge GetEdge(int index) => _edges![index];

            public readonly BuildEdge GetSingleEdge() => _edges![0];
        }
    }
}
