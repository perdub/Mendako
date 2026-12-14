using Mendako.Dns;
using Mendako.Dns.Filtering;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Filters user-defined domains via <see cref="HashSet{String}"/> with zero-allocation <see cref="ReadOnlySpan{Char}"/> lookups.
    /// </summary>
    [ScriptNode(Name = "Custom Domain Match", Category = "Filtering", Description = "Matches queried domain against manual domains or *.wildcards via HashSet<Span>. Pure router: On Match or Fallback.")]
    public sealed class DnsCustomDomainFilter : DnsScript, IDomainMatcher
    {
        private HashSetDomainMatcher _matcher = HashSetDomainMatcher.Empty;

        [Property(Hidden = true)]
        public new DnsScript? Next { get; set; }

        [Property(Name = "Domains", Description = "Custom domains, hosts entries, or *.wildcard patterns.")]
        public string[] Domains { get; set; } = [];

        [Property(Name = "Match Subdomains", Description = "Match subdomains of listed domains by default.")]
        public bool MatchSubdomains { get; set; } = true;

        [Property(Name = "On Match", Description = "Branch executed when the queried domain matches this list.")]
        public DnsScript? OnMatch { get; set; }

        [Property(Name = "Fallback", Description = "Branch executed when the queried domain does not match.")]
        public DnsScript? Fallback { get; set; }

        public bool IsMatch(ReadOnlySpan<char> domain)
        {
            return Volatile.Read(ref _matcher).IsMatch(domain);
        }

        public override ValueTask Init()
        {
            var patterns = DomainListParser.ParseLines(Domains ?? [], MatchSubdomains);
            var next = HashSetDomainMatcher.Build(patterns);
            Interlocked.Exchange(ref _matcher, next);
            return ValueTask.CompletedTask;
        }

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var matched = IsMatch(dnsContext.Domain);
            var target = matched ? OnMatch : Fallback;
            return target is not null
                ? target.Process(dnsContext, cancellationToken)
                : ValueTask.CompletedTask;
        }
    }
}
