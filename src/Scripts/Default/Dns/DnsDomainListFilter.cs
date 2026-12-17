using Mendako.Dns;
using Mendako.Dns.Filtering;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Mendako.Services;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Filters queried domains against a virtual <see cref="Models.DomainList"/> compiled into a zero-allocation <see cref="FlatDomainTrie"/>.
    /// Pure router: matching queries branch to <see cref="OnMatch"/>, non-matching queries continue via <see cref="Fallback"/>.
    /// </summary>
    [ScriptNode(Name = "Route by Domain List", Category = "Routing", Description = "Routes queried domain against a virtual Domain List (external feeds, custom rules, exceptions, nested @list includes) via FlatDomainTrie to On Match or Fallback.")]
    public sealed class DnsDomainListFilter(DomainListStore? store = null) : DnsScript, IDomainMatcher
    {
        [Property(Hidden = true)]
        public new DnsScript? Next { get; set; }

        [Property(Name = "Domain List", Description = "Virtual Domain List configured on the Domain Lists page.", OptionSource = "DomainLists")]
        public string ListName { get; set; } = string.Empty;

        [Property(Name = "On Match", Description = "Branch executed when the queried domain matches the selected Domain List.")]
        public DnsScript? OnMatch { get; set; }

        [Property(Name = "Fallback", Description = "Branch executed when the queried domain does not match.")]
        public DnsScript? Fallback { get; set; }

        public bool IsMatch(ReadOnlySpan<char> domain)
        {
            return store is not null && store.IsMatch(ListName, domain);
        }

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var questions = dnsContext.Request?.Questions;
            var qName = questions is { Count: > 0 } ? questions[0].Name : null;
            var matched = store is not null && (qName is not null
                ? store.IsMatch(ListName, qName)
                : store.IsMatch(ListName, dnsContext.Domain));
            if (matched)
            {
                dnsContext.AppliedRule = ListName;
            }
            var target = matched ? OnMatch : Fallback;
            return target is not null
                ? target.Process(dnsContext, cancellationToken)
                : ValueTask.CompletedTask;
        }
    }
}
