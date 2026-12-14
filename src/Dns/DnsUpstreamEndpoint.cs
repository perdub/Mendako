using System.Net;
using System.Net.Security;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;

namespace Mendako.Dns
{
    public sealed class DnsUpstreamEndpoint
    {
        private static readonly Lazy<DnsStubResolver> BootstrapResolver = new(() => new DnsStubResolver());

        public string RawAddress { get; }

        public DnsClient Client { get; }

        private DnsUpstreamEndpoint(string rawAddress, DnsClient client)
        {
            RawAddress = rawAddress;
            Client = client;
        }

        public static async Task<DnsUpstreamEndpoint> CreateAsync(
            string rawAddress,
            int timeoutMs,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rawAddress);

            var trimmed = rawAddress.Trim();
            if (!trimmed.Contains("://", StringComparison.Ordinal))
            {
                trimmed = $"udp://{trimmed}";
            }

            var uri = new Uri(trimmed, UriKind.Absolute);
            var scheme = uri.Scheme.ToLowerInvariant();
            var addresses = await ResolveAddressesAsync(uri, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                throw new InvalidOperationException($"Failed to resolve upstream host '{uri.IdnHost}'.");
            }

            var port = uri.Port;
            if (port < 0)
            {
                port = scheme switch
                {
                    "tls" or "quic" => 853,
                    "https" => 443,
                    _ => 53,
                };
            }

            IClientTransport[] transports = scheme switch
            {
                "udp" => [new UdpClientTransport(port), new TcpClientTransport(port)],
                "tcp" => [new TcpClientTransport(port)],
                "https" => [new HttpsClientTransport(uri)],
                "tls" =>
                [
                    new TlsClientTransport(
                        new SslClientAuthenticationOptions
                        {
                            TargetHost = uri.IdnHost,
                            AllowTlsResume = true,
                        },
                        port),
                ],
                "quic" =>
                [
                    new QuicClientTransport(
                        new SslClientAuthenticationOptions
                        {
                            TargetHost = uri.IdnHost,
                        }),
                ],
                _ => throw new NotSupportedException($"Unsupported upstream scheme '{scheme}' in '{rawAddress}'."),
            };

            var client = new DnsClient(addresses, transports, disposeTransport: true, Math.Clamp(timeoutMs, 200, 30_000));
            return new DnsUpstreamEndpoint(rawAddress, client);
        }

        private static async Task<IPAddress[]> ResolveAddressesAsync(Uri uri, CancellationToken cancellationToken)
        {
            if (uri.HostNameType != UriHostNameType.Dns)
            {
                return [IPAddress.Parse(uri.IdnHost)];
            }

            var domain = DomainName.Parse(uri.IdnHost);
            var resolver = BootstrapResolver.Value;
            var aTask = resolver.ResolveAsync<ARecord>(domain, RecordType.A, token: cancellationToken);
            var aaaaTask = resolver.ResolveAsync<AaaaRecord>(domain, RecordType.Aaaa, token: cancellationToken);

            await Task.WhenAll(aTask, aaaaTask).ConfigureAwait(false);

            return aTask.Result.Select(r => r.Address)
                .Concat(aaaaTask.Result.Select(r => r.Address))
                .Distinct()
                .ToArray();
        }
    }
}
