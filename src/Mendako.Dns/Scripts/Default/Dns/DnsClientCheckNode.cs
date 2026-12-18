using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    public enum ClientCheckMode
    {
        AnyActiveClient = 0,
        SniProxyAllowed = 1,
        SpecificClientName = 2,
        HasTag = 3,
    }

    [ScriptNode(
        Name = "Check Client",
        Category = "Clients",
        Description = "Checks DnsContext.Client (identified status, SNI Proxy permission, specific client name, or tag) and branches to On Match or Fallback.")]
    public sealed class DnsClientCheckNode : DnsScript
    {
        [Property(Hidden = true)]
        public new DnsScript? Next { get; set; }

        [Property(Name = "Check Mode", Description = "Condition evaluated against DnsContext.Client.", ShowOnNode = true, Live = true)]
        public ClientCheckMode Mode { get; set; } = ClientCheckMode.AnyActiveClient;

        [Property(Name = "Client Name", Description = "Client name to match when Check Mode is SpecificClientName.", OptionSource = "DnsClients")]
        public string ClientName { get; set; } = string.Empty;

        [Property(Name = "Tag / Token", Description = "Tag or token to match when Check Mode is HasTag.")]
        public string MatchTag { get; set; } = string.Empty;

        [Property(Name = "On Match", Description = "Branch executed when the client check passes.")]
        public DnsScript? OnMatch { get; set; }

        [Property(Name = "Fallback", Description = "Branch executed when the client check does not pass.")]
        public DnsScript? Fallback { get; set; }

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var matched = IsClientMatched(dnsContext.Client);
            var target = matched ? OnMatch : Fallback;
            return target is not null
                ? target.Process(dnsContext, cancellationToken)
                : ValueTask.CompletedTask;
        }

        internal bool IsClientMatched(DnsClientIdentity? client)
        {
            if (client is null || !client.Enabled)
            {
                return false;
            }

            return Mode switch
            {
                ClientCheckMode.AnyActiveClient => true,
                ClientCheckMode.SniProxyAllowed => client.AllowSniProxyAccess,
                ClientCheckMode.SpecificClientName => !string.IsNullOrWhiteSpace(ClientName)
                    && string.Equals(client.Name, ClientName.Trim(), StringComparison.OrdinalIgnoreCase),
                ClientCheckMode.HasTag => !string.IsNullOrWhiteSpace(MatchTag)
                    && (client.Tags.Any(t => string.Equals(t, MatchTag.Trim(), StringComparison.OrdinalIgnoreCase))
                        || client.Tokens.Any(t => string.Equals(t, MatchTag.Trim(), StringComparison.OrdinalIgnoreCase))),
                _ => false,
            };
        }
    }
}
