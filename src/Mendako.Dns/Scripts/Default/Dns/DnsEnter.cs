using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// This node does nothing except being default in graph.
    /// </summary>
    [ScriptNode(Name = "DNS Entry", Category = "Core", Description = "Entry point for all incoming DNS queries (UDP/TCP/DoH/DoT/DoQ).")]
    public class DnsEnter : DnsScript, IPipelineEntryScript
    {
        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            return Next!.Process(dnsContext, cancellationToken);
        }
    }
}
