using Mendako.Dns;

namespace Mendako.Scripts.Interfaces
{
    public interface IDnsScript : IScript
    {
        ValueTask Process(DnsContext dnsContext);
    }
}
