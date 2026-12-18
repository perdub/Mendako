using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Mendako.Services;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Serves authoritative DNS answers (A, AAAA, CNAME, TXT, MX, NS, SOA, PTR, SRV, CAA, wildcards, and dynamic interface IPs)
    /// from the database-backed <see cref="AuthoritativeDnsStore"/>.
    /// Queries outside configured zones fall through to <see cref="Fallback"/> (or <see cref="DnsScript.Next"/>).
    /// </summary>
    [ScriptNode(Name = "Authoritative DNS (Zones)", Category = "Resolvers", Description = "Serves local DNS Zones & Records from database (wildcards, SOA, TXT, ACME DNS-01, InterfaceA/AAAA); unknown domains go to Fallback.")]
    public sealed class DnsAuthoritativeServer(AuthoritativeDnsStore? store = null) : DnsScript
    {
        [Property(Hidden = true)]
        public new DnsScript? Next { get; set; }

        [Property(Name = "Fallback", Description = "Branch invoked when the queried domain is not inside any authoritative zone.")]
        public DnsScript? Fallback { get; set; }

        public override async ValueTask Init()
        {
            if (store is not null && store.LoadedZoneNames.Count == 0)
            {
                await store.ReloadAsync().ConfigureAwait(false);
            }
        }

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            if (store is not null && store.TryResolve(dnsContext, out var response) && response is not null)
            {
                dnsContext.ResolutionSource = "Authoritative";
                dnsContext.Response = response;
                return ValueTask.CompletedTask;
            }

            var target = Fallback ?? Next;
            return target is not null
                ? target.Process(dnsContext, cancellationToken)
                : ValueTask.CompletedTask;
        }
    }
}
