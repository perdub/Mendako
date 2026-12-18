using Mendako.Dns;
using Mendako.Scripts.Attributes;

namespace Mendako.Scripts.Interfaces
{
    public abstract class DnsScript : Script
    {
        public abstract ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default);

        /// <summary>
        /// Represent base default node.
        /// </summary>
        [Property(Name = "next-node", Description = "Default link to the next node.")]
        public DnsScript? Next { get; set; }

        public Guid? NextId => Next?.Id;
    }
}
