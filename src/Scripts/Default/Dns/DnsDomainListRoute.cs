using Mendako.Dns;
using Mendako.Dns.Filtering;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Routes queries matching any configured domain or *.wildcard pattern to <see cref="DnsScript.Next"/>,
    /// and all others to <see cref="Fallback"/>.
    /// </summary>
    [ScriptNode(Name = "Route by Domain List", Category = "Routing", Description = "Routes domains matching the configured list to next-node and others to Fallback.")]
    public sealed class DnsDomainListRoute : DnsScript
    {
        private FlatDomainTrie _trie = FlatDomainTrie.Empty;

        [Property(Name = "Domains", Description = "Domain list or *.wildcard patterns routed to Next.")]
        public string[] Domains { get; set; } = [];

        [Property(Name = "Match Subdomains", Description = "Match subdomains of listed domains by default.")]
        public bool MatchSubdomains { get; set; } = true;

        [Property(Name = "Fallback", Description = "Branch invoked when the domain does not match.")]
        public DnsScript? Fallback { get; set; }

        public override ValueTask Init()
        {
            var patterns = DomainListParser.ParseLines(Domains ?? [], MatchSubdomains);
            var nextTrie = FlatDomainTrie.Build(patterns);
            Interlocked.Exchange(ref _trie, nextTrie);
            return ValueTask.CompletedTask;
        }

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var matched = Volatile.Read(ref _trie).IsMatch(dnsContext.Domain);
            var target = matched ? Next : Fallback;
            return target is not null
                ? target.Process(dnsContext, cancellationToken)
                : ValueTask.CompletedTask;
        }
    }
}
