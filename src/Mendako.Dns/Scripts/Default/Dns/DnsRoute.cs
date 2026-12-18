using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using System.Text.RegularExpressions;

namespace Mendako.Scripts.Default.Dns
{
    [ScriptNode(Name = "Route by Regex", Category = "Routing", Description = "Routes domains matching a regular expression to next-node and others to Fallback.")]
    public class DnsRoute : DnsScript
    {
        [Property(Name = "Regex to match")]
        public string _Regex { get; set; }

        [Property(Name = "Fallback")]
        public DnsScript Fallback { get; set; }
        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var isMatch = Regex.Match(dnsContext.Domain, _Regex).Success;
            if (isMatch)
                return Next!.Process(dnsContext, cancellationToken);
            else
                return Fallback.Process(dnsContext, cancellationToken);
        }
    }
}
