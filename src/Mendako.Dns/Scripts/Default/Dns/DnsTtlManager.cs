using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Enforces minimum, maximum, or fixed TTL bounds across DNS response records.
    /// Can wrap a downstream node (invoking <see cref="DnsScript.Next"/> first when <see cref="DnsContext.Response"/> is null)
    /// or run after an upstream node.
    /// </summary>
    [ScriptNode(Name = "TTL Limiter / Override", Category = "Responses", Description = "Clamps or overrides record TTLs (MinTtl, MaxTtl, OverrideTtl) on DNS responses.")]
    public sealed class DnsTtlManager : DnsScript
    {
        [Property(Name = "Min TTL (Seconds)", Description = "Lower bound for record TTL (0 = disabled).")]
        public int MinTtl { get; set; } = 0;

        [Property(Name = "Max TTL (Seconds)", Description = "Upper bound for record TTL (0 = disabled).")]
        public int MaxTtl { get; set; } = 0;

        [Property(Name = "Override TTL (Seconds)", Description = "If > 0, replaces TTL on all non-OPT records.")]
        public int OverrideTtl { get; set; } = 0;

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            if (dnsContext.Response is null && Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }

            if (dnsContext.Response is null)
            {
                return;
            }

            RewriteRecordList(dnsContext.Response.AnswerRecords);
            RewriteRecordList(dnsContext.Response.AuthorityRecords);
            RewriteRecordList(dnsContext.Response.AdditionalRecords);
        }

        private void RewriteRecordList(List<DnsRecordBase> records)
        {
            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];
                if (record is OptRecord)
                {
                    continue;
                }

                var nextTtl = ComputeAdjustedTtl(record.TimeToLive);
                if (nextTtl != record.TimeToLive)
                {
                    records[i] = DnsRecordHelper.CloneRecord(record, nextTtl);
                }
            }
        }

        private int ComputeAdjustedTtl(int currentTtl)
        {
            if (OverrideTtl > 0)
            {
                return OverrideTtl;
            }

            var ttl = Math.Max(0, currentTtl);
            if (MinTtl > 0 && ttl < MinTtl)
            {
                ttl = MinTtl;
            }

            if (MaxTtl > 0 && ttl > MaxTtl)
            {
                ttl = MaxTtl;
            }

            return ttl;
        }
    }
}
