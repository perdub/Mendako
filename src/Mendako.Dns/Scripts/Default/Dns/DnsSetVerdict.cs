using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    public enum SetVerdictMode
    {
        Block = 0,
        Allow = 1,
        Reset = 2,
    }

    /// <summary>
    /// Updates <see cref="DnsContext.Verdict"/> (Block, Allow, or Reset) and forwards execution to <see cref="DnsScript.Next"/> if connected.
    /// </summary>
    [ScriptNode(Name = "Mark Verdict (Block / Allow)", Category = "Filtering", Description = "Marks Block/Allow/Reset on DnsContext.Verdict (for Split & Merge branches) and continues to next-node.")]
    public sealed class DnsSetVerdict : DnsScript
    {
        [Property(Name = "Verdict", Description = "Flag applied to FilterVerdict on DnsContext.", ShowOnNode = true, Live = true)]
        public SetVerdictMode VerdictMode { get; set; } = SetVerdictMode.Block;

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var verdict = dnsContext.Verdict;
            switch (VerdictMode)
            {
                case SetVerdictMode.Block:
                    verdict.IsBlocked = true;
                    break;
                case SetVerdictMode.Allow:
                    verdict.IsAllowed = true;
                    break;
                case SetVerdictMode.Reset:
                    verdict = default;
                    break;
            }

            dnsContext.Verdict = verdict;

            return Next is not null
                ? Next.Process(dnsContext, cancellationToken)
                : ValueTask.CompletedTask;
        }
    }
}
