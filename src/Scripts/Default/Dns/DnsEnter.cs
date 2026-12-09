using Mendako.Dns;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// This node does nothing except being default in graph.
    /// </summary>
    public class DnsEnter : DnsScript
    {
        public override ValueTask Process(DnsContext dnsContext)
        {
            return Next!.Process(dnsContext);                        
        }
    }
}
