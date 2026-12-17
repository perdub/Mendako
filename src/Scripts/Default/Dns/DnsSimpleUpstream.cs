using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using System.Net;

namespace Mendako.Scripts.Default.Dns
{
    [ScriptNode(Name = "Simple Upstream (1 IP)", Category = "Resolvers", Description = "Forwards DNS queries to a single UDP/TCP upstream IP address.")]
    public sealed class DnsSimpleUpstream(ILogger<DnsSimpleUpstream> logger) : DnsScript
    {
        private readonly SemaphoreSlim _initLock = new(1, 1);
        private DnsUpstreamEndpoint? _endpoint;

        [Property(Name = "Upstream IP", Description = "Upstream DNS resolver IP address")]
        public string UpstreamIp { get; set; } = "1.1.1.1";

        [Property(Name = "Timeout (ms)", Description = "Upstream request timeout in milliseconds")]
        public int TimeoutMs { get; set; } = 5000;

        public override async ValueTask Init()
        {
            await EnsureEndpointAsync(forceRebuild: true, CancellationToken.None).ConfigureAwait(false);
        }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var endpoint = Volatile.Read(ref _endpoint)
                ?? await EnsureEndpointAsync(forceRebuild: false, cancellationToken).ConfigureAwait(false);

            var resp = await endpoint.SendAsync(dnsContext.Request, cancellationToken).ConfigureAwait(false);
            if (resp is not null)
            {
                dnsContext.Response = resp;
                dnsContext.ResolutionSource ??= "Upstream";
            }

            if (Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Exchange(ref _endpoint, null)?.Dispose();
                _initLock.Dispose();
            }

            base.Dispose(disposing);
        }

        private async Task<DnsUpstreamEndpoint> EnsureEndpointAsync(bool forceRebuild, CancellationToken cancellationToken)
        {
            if (!forceRebuild)
            {
                var existing = Volatile.Read(ref _endpoint);
                if (existing is not null)
                {
                    return existing;
                }
            }

            await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!forceRebuild && _endpoint is not null)
                {
                    return _endpoint;
                }

                var created = await DnsUpstreamEndpoint.CreateAsync($"udp://{UpstreamIp}", TimeoutMs, cancellationToken).ConfigureAwait(false);
                var previous = Interlocked.Exchange(ref _endpoint, created);
                previous?.Dispose();
                return created;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to initialize Simple Upstream endpoint '{Upstream}'.", UpstreamIp);
                throw;
            }
            finally
            {
                _initLock.Release();
            }
        }
    }
}
