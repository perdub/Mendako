using Mendako.Dns;
using Mendako.Dns.Filtering;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Filters user-defined domains via <see cref="HashSet{String}"/> with zero-allocation <see cref="ReadOnlySpan{Char}"/> lookups.
    /// </summary>
    public sealed class DnsCustomDomainFilter : DnsScript, IDomainMatcher
    {
        private HashSetDomainMatcher _matcher = HashSetDomainMatcher.Empty;

        [Property(Name = "Domains", Description = "Custom domains, hosts entries, or *.wildcard patterns.")]
        public string[] Domains { get; set; } = [];

        [Property(Name = "Mode", Description = "Whether matched domains mark FilterVerdict as Blocked or Allowed.")]
        public DomainFilterMode Mode { get; set; } = DomainFilterMode.Block;

        [Property(Name = "Match Subdomains", Description = "Match subdomains of listed domains by default.")]
        public bool MatchSubdomains { get; set; } = true;

        [Property(Name = "On Match", Description = "Optional branch invoked when a domain matches (e.g., response/block node).")]
        public DnsScript? OnMatch { get; set; }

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

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            if (IsMatch(dnsContext.Domain))
            {
                var verdict = dnsContext.Verdict;
                if (Mode == DomainFilterMode.Allow)
                {
                    verdict.IsAllowed = true;
                }
                else
                {
                    verdict.IsBlocked = true;
                }
                dnsContext.Verdict = verdict;

                if (OnMatch is not null)
                {
                    await OnMatch.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }

            if (Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
