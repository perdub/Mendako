using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    public enum SplitExecutionMode
    {
        Sequential = 0,
        Parallel = 1,
    }

    public enum MergeVerdictMode
    {
        BlockUnlessAllowed = 0,
        AnyBlocked = 1,
        AllBlocked = 2,
    }

    /// <summary>
    /// Fans out a DNS query across multiple filter/processing branches, merges their <see cref="FilterVerdict"/> results,
    /// and routes blocked vs allowed outcomes.
    /// </summary>
    [ScriptNode(Name = "Split & Merge Branches", Category = "Filtering", Description = "Runs multiple branches, merges Block/Allow verdicts, and routes blocked requests to On Blocked or clean requests to next-node.")]
    public sealed class DnsSplitMerge : DnsScript
    {
        [Property(Name = "Branches", Description = "Outgoing branches evaluated for every query.")]
        public List<DnsScript> Branches { get; set; } = [];

        [Property(Name = "Execution Mode", Description = "Evaluate branches sequentially or in parallel.")]
        public SplitExecutionMode ExecutionMode { get; set; } = SplitExecutionMode.Sequential;

        [Property(Name = "Merge Mode", Description = "How branch FilterVerdict flags are combined.", ShowOnNode = true, Live = true)]
        public MergeVerdictMode MergeMode { get; set; } = MergeVerdictMode.BlockUnlessAllowed;

        [Property(Name = "On Blocked", Description = "Optional branch invoked when merged verdict is blocked.")]
        public DnsScript? OnBlocked { get; set; }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var branches = Branches.Where(b => b is not null).ToList();
            if (branches.Count == 0)
            {
                if (Next is not null)
                {
                    await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            var branchContexts = new DnsContext[branches.Count];
            for (var i = 0; i < branches.Count; i++)
            {
                branchContexts[i] = CreateBranchContext(dnsContext);
            }

            if (ExecutionMode == SplitExecutionMode.Parallel && branches.Count > 1)
            {
                var tasks = new Task[branches.Count];
                for (var i = 0; i < branches.Count; i++)
                {
                    tasks[i] = branches[i].Process(branchContexts[i], cancellationToken).AsTask();
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            else
            {
                for (var i = 0; i < branches.Count; i++)
                {
                    await branches[i].Process(branchContexts[i], cancellationToken).ConfigureAwait(false);
                }
            }

            var anyBlocked = false;
            var anyAllowed = false;
            var blockedCount = 0;
            ARSoft.Tools.Net.Dns.DnsMessage? firstBlockedResponse = null;

            foreach (var bCtx in branchContexts)
            {
                var branchAllowed = bCtx.Verdict.IsAllowed;
                var branchBlocked = bCtx.Verdict.IsBlocked || (bCtx.Response is not null && !branchAllowed);

                if (branchAllowed)
                {
                    anyAllowed = true;
                }

                if (branchBlocked)
                {
                    anyBlocked = true;
                    blockedCount++;
                    firstBlockedResponse ??= bCtx.Response;
                }
            }

            var mergedVerdict = new FilterVerdict
            {
                IsBlocked = MergeMode == MergeVerdictMode.AllBlocked
                    ? blockedCount == branchContexts.Length
                    : anyBlocked,
                IsAllowed = MergeMode == MergeVerdictMode.AnyBlocked
                    ? false
                    : anyAllowed,
            };

            dnsContext.Verdict = new FilterVerdict
            {
                IsBlocked = dnsContext.Verdict.IsBlocked || mergedVerdict.IsBlocked,
                IsAllowed = dnsContext.Verdict.IsAllowed || mergedVerdict.IsAllowed,
            };

            if (dnsContext.Verdict.EffectiveBlocked)
            {
                if (firstBlockedResponse is not null)
                {
                    dnsContext.Response = firstBlockedResponse;
                }

                if (OnBlocked is not null)
                {
                    await OnBlocked.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if (Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }

        private static DnsContext CreateBranchContext(DnsContext parent)
        {
            var queryArgs = new ARSoft.Tools.Net.Dns.QueryReceivedEventArgs(
                parent.Request,
                parent.TransportProtocol,
                parent.RemoteEndpoint);

            return new DnsContext(queryArgs)
            {
                Request = parent.Request,
            };
        }
    }
}
