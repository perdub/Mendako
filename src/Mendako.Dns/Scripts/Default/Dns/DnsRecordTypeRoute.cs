using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Routes DNS queries by question <see cref="RecordType"/> to <see cref="DnsScript.Next"/> or <see cref="Fallback"/>.
    /// </summary>
    [ScriptNode(Name = "Route by Record Type", Category = "Routing", Description = "Routes matching DNS query types (A, AAAA, TXT, etc.) to next-node and others to Fallback.")]
    public sealed class DnsRecordTypeRoute : DnsScript
    {
        private HashSet<RecordType> _matchedTypes = [];

        [Property(Name = "Record Types", Description = "Question record types routed to Next.")]
        public List<RecordType> RecordTypes { get; set; } = [RecordType.A, RecordType.Aaaa];

        [Property(Name = "Fallback", Description = "Branch invoked when the record type does not match.")]
        public DnsScript? Fallback { get; set; }

        public override ValueTask Init()
        {
            var nextSet = new HashSet<RecordType>(RecordTypes ?? []);
            Interlocked.Exchange(ref _matchedTypes, nextSet);
            return ValueTask.CompletedTask;
        }

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var qType = dnsContext.Request?.Questions.FirstOrDefault()?.RecordType;
            var matched = qType.HasValue && Volatile.Read(ref _matchedTypes).Contains(qType.Value);
            var target = matched ? Next : Fallback;
            return target is not null
                ? target.Process(dnsContext, cancellationToken)
                : ValueTask.CompletedTask;
        }
    }
}
