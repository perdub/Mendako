namespace Mendako.Dns.Filtering
{
    /// <summary>
    /// Immutable, flattened array-based reverse domain trie providing zero-allocation lookups over <see cref="ReadOnlySpan{Char}"/>.
    /// No managed reference pointers live inside the hot lookup arrays so GC scanning overhead is eliminated.
    /// </summary>
    public sealed class FlatDomainTrie : IDomainMatcher
    {
        public static FlatDomainTrie Empty { get; } = new([new TrieNode(0, 0, TrieNodeFlags.None)], [], 0);

        [Flags]
        private enum TrieNodeFlags : byte
        {
            None = 0,
            Terminal = 1,
            MatchSubdomains = 2,
            AllowTerminal = 4,
            AllowSubdomains = 8,
        }

        private readonly record struct TrieNode(int EdgeStart, ushort EdgeCount, TrieNodeFlags Flags);

        private readonly record struct TrieEdge(char Key, int ChildIndex);

        private readonly TrieNode[] _nodes;
        private readonly TrieEdge[] _edges;

        public int DomainCount { get; }

        public int NodeCount => _nodes.Length;

        public int EdgeCount => _edges.Length;

        private FlatDomainTrie(TrieNode[] nodes, TrieEdge[] edges, int domainCount)
        {
            _nodes = nodes;
            _edges = edges;
            DomainCount = domainCount;
        }

        public static FlatDomainTrie Build(IEnumerable<DomainPattern> patterns)
        {
            ArgumentNullException.ThrowIfNull(patterns);

            var builders = new List<BuildNode> { new() };
            var domainCount = 0;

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

            var nodes = new TrieNode[builders.Count];
            var totalEdges = 0;
            for (var i = 0; i < builders.Count; i++)
            {
                totalEdges += builders[i].EdgeCount;
            }

            var edges = totalEdges == 0 ? [] : new TrieEdge[totalEdges];
            var edgeCursor = 0;

            for (var i = 0; i < builders.Count; i++)
            {
                var b = builders[i];
                var count = b.EdgeCount;
                if (count > 0)
                {
                    b.CopySortedEdgesTo(edges, edgeCursor);
                }

                nodes[i] = new TrieNode(edgeCursor, (ushort)count, b.Flags);
                edgeCursor += count;
            }

            return new FlatDomainTrie(nodes, edges, domainCount);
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
                nodeIdx = FindChild(_edges, _nodes[nodeIdx].EdgeStart, _nodes[nodeIdx].EdgeCount, '.');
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
                nodeIdx = FindChild(_edges, _nodes[nodeIdx].EdgeStart, _nodes[nodeIdx].EdgeCount, '.');
                if (nodeIdx < 0)
                {
                    return true;
                }
            }

            return true;
        }

        private bool StepLabelChars(ReadOnlySpan<char> label, ref int nodeIdx)
        {
            for (var i = label.Length - 1; i >= 0; i--)
            {
                var ch = AsciiToLower(label[i]);
                var node = _nodes[nodeIdx];
                var nextIdx = FindChild(_edges, node.EdgeStart, node.EdgeCount, ch);
                if (nextIdx < 0)
                {
                    return false;
                }

                nodeIdx = nextIdx;
            }

            return true;
        }

        private int StepLabelWireBytes(ReadOnlySpan<byte> labelBytes, ref int nodeIdx)
        {
            for (var i = labelBytes.Length - 1; i >= 0; i--)
            {
                var b = labelBytes[i];
                if ((b & 0x80) != 0)
                {
                    return -1;
                }

                var ch = AsciiByteToLower(b);
                var node = _nodes[nodeIdx];
                var nextIdx = FindChild(_edges, node.EdgeStart, node.EdgeCount, ch);
                if (nextIdx < 0)
                {
                    return 0;
                }

                nodeIdx = nextIdx;
            }

            return 1;
        }

        private static bool UpdateSubdomainMatch(TrieNodeFlags flags, bool matched) =>
            ((flags & TrieNodeFlags.AllowSubdomains) == 0)
            & (((flags & TrieNodeFlags.MatchSubdomains) != 0) | matched);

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
            for (var i = span.Length - 1; i >= 0; i--)
            {
                var ch = AsciiToLower(span[i]);
                var node = _nodes[nodeIdx];
                var nextIdx = FindChild(_edges, node.EdgeStart, node.EdgeCount, ch);
                if (nextIdx < 0)
                {
                    return matched;
                }

                nodeIdx = nextIdx;
                var flags = _nodes[nodeIdx].Flags;
                if (i == 0)
                {
                    if ((flags & TrieNodeFlags.AllowTerminal) != 0)
                    {
                        return false;
                    }

                    if ((flags & TrieNodeFlags.Terminal) != 0)
                    {
                        return true;
                    }

                    return matched;
                }

                if (span[i - 1] == '.')
                {
                    if ((flags & TrieNodeFlags.AllowSubdomains) != 0)
                    {
                        matched = false;
                    }
                    else if ((flags & TrieNodeFlags.MatchSubdomains) != 0)
                    {
                        matched = true;
                    }
                }
            }

            return matched;
        }

        private static int FindChild(TrieEdge[] edges, int start, int count, char key)
        {
            if (count == 0)
            {
                return -1;
            }

            if (count <= 8)
            {
                var end = start + count;
                for (var i = start; i < end; i++)
                {
                    var edgeKey = edges[i].Key;
                    if (edgeKey == key)
                    {
                        return edges[i].ChildIndex;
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
                var midKey = edges[mid].Key;
                if (midKey == key)
                {
                    return edges[mid].ChildIndex;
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

        private static char AsciiToLower(char c)
        {
            return (uint)(c - 'A') <= ('Z' - 'A') ? (char)(c | 0x20) : c;
        }

        private static char AsciiByteToLower(byte b)
        {
            return (uint)(b - 'A') <= ('Z' - 'A') ? (char)(b | 0x20) : (char)b;
        }

        private struct BuildNode
        {
            private List<TrieEdge>? _edges;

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
                _edges ??= new List<TrieEdge>(2);
                _edges.Add(new TrieEdge(ch, childIndex));
            }

            public readonly void CopySortedEdgesTo(TrieEdge[] destination, int offset)
            {
                if (_edges is null || _edges.Count == 0)
                {
                    return;
                }

                _edges.Sort(static (a, b) => a.Key.CompareTo(b.Key));
                for (var i = 0; i < _edges.Count; i++)
                {
                    destination[offset + i] = _edges[i];
                }
            }
        }
    }
}
