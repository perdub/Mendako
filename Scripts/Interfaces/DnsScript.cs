using Mendako.Dns;
using Mendako.Scripts.Attributes;

namespace Mendako.Scripts.Interfaces
{
    public abstract class DnsScript : Script
    {
        public abstract ValueTask Process(DnsContext dnsContext);

        /// <summary>
        /// Represent base default node.
        /// </summary>
        public DnsScript? Next { get; set; }
        [Property(Name = "next-node", Description = "Default link to the next node.")]
        public Guid NextId { get
            {
                return Next!.Id;
            } }
    }
}
