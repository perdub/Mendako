using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Mendako.Services;

namespace Mendako.Scripts.Default.Dns
{
    [ScriptNode(
        Name = "Identify Client (FusionCache)",
        Category = "Clients",
        Description = "Resolves the DNS client by DoH path token, DoT/DoQ/DoH domain or subdomain, or client IP/CIDR using FusionCache and sets DnsContext.Client.")]
    public sealed class DnsClientIdentifyNode(DnsClientStore? clientStore = null) : DnsScript
    {
        [Property(Name = "Cache TTL (Seconds)", Description = "Duration in seconds to cache resolved client matches in FusionCache.")]
        public int CacheTtlSeconds { get; set; } = 60;

        [Property(Name = "Include Disabled Clients", Description = "Populate DnsContext.Client even when a matched client is disabled.")]
        public bool IncludeDisabledClients { get; set; } = false;

        [Property(Name = "On Unidentified (Optional)", Description = "Optional branch executed when no client matches; if unconnected, falls through to next-node.")]
        public DnsScript? OnUnidentified { get; set; }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            if (clientStore is not null)
            {
                dnsContext.Client = await clientStore.ResolveClientAsync(
                    dnsContext.RequestToken,
                    dnsContext.RequestHost,
                    dnsContext.RemoteEndpoint?.Address,
                    CacheTtlSeconds,
                    IncludeDisabledClients,
                    cancellationToken).ConfigureAwait(false);
            }

            if (dnsContext.Client is null && OnUnidentified is not null)
            {
                await OnUnidentified.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
