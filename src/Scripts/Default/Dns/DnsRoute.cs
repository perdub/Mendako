using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using System.Text.RegularExpressions;

namespace Mendako.Scripts.Default.Dns
{
    public class DnsRoute : DnsScript
    {
        [Property(Name = "Regex to match")]
        public string _Regex { get; set; }

        [Property(Name = "Fallback")]
        public DnsScript Fallback { get; set; }
        public override ValueTask Process(DnsContext dnsContext)
        {
            var isMatch = Regex.Match(dnsContext.Domain, _Regex).Success;
            if (isMatch)
                return Next!.Process(dnsContext);
            else
                return Fallback.Process(dnsContext);
        }
    }
}
