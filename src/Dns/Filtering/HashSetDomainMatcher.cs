namespace Mendako.Dns.Filtering
{
    /// <summary>
    /// Domain matcher backed by <see cref="HashSet{String}"/> with zero-allocation <see cref="ReadOnlySpan{Char}"/> alternate lookups.
    /// Supports per-node/per-domain exceptions matching <see cref="FlatDomainTrie"/> specificity semantics.
    /// </summary>
    public sealed class HashSetDomainMatcher : IDomainMatcher
    {
        public static HashSetDomainMatcher Empty { get; } = new(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        private readonly HashSet<string> _exactDomains;
        private readonly HashSet<string> _subdomainDomains;
        private readonly HashSet<string> _allowExactDomains;
        private readonly HashSet<string> _allowSubdomainDomains;
        private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _exactLookup;
        private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _subdomainLookup;
        private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _allowExactLookup;
        private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _allowSubdomainLookup;

        public int ExactCount => _exactDomains.Count;

        public int SubdomainCount => _subdomainDomains.Count;

        private HashSetDomainMatcher(
            HashSet<string> exactDomains,
            HashSet<string> subdomainDomains,
            HashSet<string> allowExactDomains,
            HashSet<string> allowSubdomainDomains)
        {
            _exactDomains = exactDomains;
            _subdomainDomains = subdomainDomains;
            _allowExactDomains = allowExactDomains;
            _allowSubdomainDomains = allowSubdomainDomains;
            _exactLookup = _exactDomains.GetAlternateLookup<ReadOnlySpan<char>>();
            _subdomainLookup = _subdomainDomains.GetAlternateLookup<ReadOnlySpan<char>>();
            _allowExactLookup = _allowExactDomains.GetAlternateLookup<ReadOnlySpan<char>>();
            _allowSubdomainLookup = _allowSubdomainDomains.GetAlternateLookup<ReadOnlySpan<char>>();
        }

        public static HashSetDomainMatcher Build(IEnumerable<DomainPattern> patterns)
        {
            ArgumentNullException.ThrowIfNull(patterns);

            var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sub = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allowExact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allowSub = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var pattern in patterns)
            {
                var trimmed = pattern.Domain.Trim().Trim('.');
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (pattern.IsException)
                {
                    allowExact.Add(trimmed);
                    if (pattern.MatchSubdomains)
                    {
                        allowSub.Add(trimmed);
                    }
                }
                else
                {
                    exact.Add(trimmed);
                    if (pattern.MatchSubdomains)
                    {
                        sub.Add(trimmed);
                    }
                }
            }

            if (exact.Count == 0 && sub.Count == 0 && allowExact.Count == 0 && allowSub.Count == 0)
            {
                return Empty;
            }

            return new HashSetDomainMatcher(exact, sub, allowExact, allowSub);
        }

        public bool IsMatch(ReadOnlySpan<char> domain)
        {
            var span = domain.Trim('.');
            if (span.IsEmpty)
            {
                return false;
            }

            if (_allowExactDomains.Count > 0 && _allowExactLookup.Contains(span))
            {
                return false;
            }

            if (_exactDomains.Count > 0 && _exactLookup.Contains(span))
            {
                return true;
            }

            if (_subdomainDomains.Count == 0)
            {
                return false;
            }

            var current = span;
            while (!current.IsEmpty)
            {
                if (_allowSubdomainDomains.Count > 0 && _allowSubdomainLookup.Contains(current))
                {
                    return false;
                }

                if (_subdomainLookup.Contains(current))
                {
                    return true;
                }

                var dotIdx = current.IndexOf('.');
                if (dotIdx < 0)
                {
                    break;
                }

                current = current[(dotIdx + 1)..];
            }

            return false;
        }
    }
}
