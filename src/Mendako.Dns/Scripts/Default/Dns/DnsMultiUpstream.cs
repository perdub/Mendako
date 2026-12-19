using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    public enum UpstreamSelectionStrategy
    {
        Sequential = 0,
        RoundRobin = 1,
        Random = 2,
        ParallelFirst = 3,
    }

    /// <summary>
    /// Multi-protocol upstream DNS forwarder adapted from AdMolester URI parsing (<c>udp://</c>, <c>tcp://</c>, <c>tls://</c>, <c>quic://</c>, <c>https://</c>)
    /// with Sequential, Round-Robin, Random, and ParallelFirst selection strategies.
    /// </summary>
    [ScriptNode(Name = "Multi Upstream Resolver", Category = "Resolvers", Description = "Forwards queries to UDP/TCP/DoT/DoQ/DoH upstreams with Sequential, RoundRobin, Random, or ParallelFirst strategy.")]
    public sealed class DnsMultiUpstream(ILogger<DnsMultiUpstream> logger) : DnsScript
    {
        private readonly SemaphoreSlim _initLock = new(1, 1);
        private DnsUpstreamEndpoint[] _endpoints = [];
        private int _roundRobinCounter = -1;

        [Property(Name = "Upstreams", Description = "Upstream URIs: udp://1.1.1.1, tcp://8.8.8.8, tls://dns.google, quic://dns.adguard-dns.com, https://cloudflare-dns.com/dns-query")]
        public string[] Upstreams { get; set; } = ["udp://1.1.1.1", "udp://8.8.8.8"];

        [Property(Name = "Strategy", Description = "How upstream servers are queried.", ShowOnNode = true, Live = true)]
        public UpstreamSelectionStrategy Strategy { get; set; } = UpstreamSelectionStrategy.Sequential;

        [Property(Name = "Max Attempts", Description = "Maximum upstream attempts for Sequential, RoundRobin, and Random strategies.")]
        public int MaxAttempts { get; set; } = 3;

        [Property(Name = "Timeout (ms)", Description = "Per-upstream query timeout in milliseconds.")]
        public int TimeoutMs { get; set; } = 3000;

        [Property(Hidden = true)]
        public new DnsScript? Next { get; set; }

        [Property(Name = "Fallback", Description = "Optional branch invoked when all upstream attempts fail.")]
        public DnsScript? Fallback { get; set; }

        public override async ValueTask Init()
        {
            await EnsureEndpointsInitializedAsync(forceRebuild: true, CancellationToken.None).ConfigureAwait(false);
        }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var endpoints = Volatile.Read(ref _endpoints);
            if (endpoints.Length == 0)
            {
                endpoints = await EnsureEndpointsInitializedAsync(forceRebuild: false, cancellationToken).ConfigureAwait(false);
            }

            if (endpoints.Length == 0)
            {
                await HandleFailureAsync(dnsContext, cancellationToken).ConfigureAwait(false);
                return;
            }

            var response = Strategy == UpstreamSelectionStrategy.ParallelFirst && endpoints.Length > 1
                ? await QueryParallelFirstAsync(endpoints, dnsContext.Request, cancellationToken).ConfigureAwait(false)
                : await QueryOrderedAttemptsAsync(endpoints, dnsContext.Request, cancellationToken).ConfigureAwait(false);

            if (response is null)
            {
                await HandleFailureAsync(dnsContext, cancellationToken).ConfigureAwait(false);
                return;
            }

            dnsContext.ResolutionSource ??= "Upstream";
            dnsContext.Response = response;

            if (Next is not null)
            {
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                var previous = Interlocked.Exchange(ref _endpoints, []);
                foreach (var endpoint in previous)
                {
                    endpoint.Dispose();
                }

                _initLock.Dispose();
            }

            base.Dispose(disposing);
        }

        private async Task<DnsUpstreamEndpoint[]> EnsureEndpointsInitializedAsync(
            bool forceRebuild,
            CancellationToken cancellationToken)
        {
            if (!forceRebuild)
            {
                var current = Volatile.Read(ref _endpoints);
                if (current.Length > 0)
                {
                    return current;
                }
            }

            await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!forceRebuild && _endpoints.Length > 0)
                {
                    return _endpoints;
                }

                var rawList = (Upstreams ?? [])
                    .Where(u => !string.IsNullOrWhiteSpace(u))
                    .Select(u => u.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var built = new List<DnsUpstreamEndpoint>(rawList.Length);
                foreach (var raw in rawList)
                {
                    try
                    {
                        var endpoint = await DnsUpstreamEndpoint.CreateAsync(raw, TimeoutMs, cancellationToken).ConfigureAwait(false);
                        built.Add(endpoint);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Failed to initialize upstream endpoint '{Upstream}'.", raw);
                    }
                }

                var array = built.ToArray();
                var previous = Interlocked.Exchange(ref _endpoints, array);
                foreach (var oldEndpoint in previous)
                {
                    oldEndpoint.Dispose();
                }

                return array;
            }
            finally
            {
                _initLock.Release();
            }
        }

        private async Task<DnsMessage?> QueryOrderedAttemptsAsync(
            DnsUpstreamEndpoint[] endpoints,
            DnsMessage request,
            CancellationToken cancellationToken)
        {
            if (endpoints.Length == 1)
            {
                try
                {
                    var single = await endpoints[0].SendAsync(request, cancellationToken).ConfigureAwait(false);
                    return single;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Upstream '{Upstream}' failed for query {Domain}.", endpoints[0].RawAddress, request.Questions.FirstOrDefault()?.Name);
                    return null;
                }
            }

            var attempts = Math.Min(Math.Max(1, MaxAttempts), endpoints.Length);
            var order = SelectCandidateIndices(endpoints.Length);

            DnsMessage? fallbackServFail = null;

            for (var i = 0; i < attempts; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var endpoint = endpoints[order[i]];

                try
                {
                    var resp = await endpoint.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    if (resp is not null && resp.ReturnCode != ReturnCode.ServerFailure)
                    {
                        return resp;
                    }

                    fallbackServFail ??= resp;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Upstream '{Upstream}' failed for query {Domain}.", endpoint.RawAddress, request.Questions.FirstOrDefault()?.Name);
                }
            }

            return fallbackServFail;
        }

        private async Task<DnsMessage?> QueryParallelFirstAsync(
            DnsUpstreamEndpoint[] endpoints,
            DnsMessage request,
            CancellationToken cancellationToken)
        {
            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            raceCts.CancelAfter(Math.Clamp(TimeoutMs, 200, 30_000));

            var tasks = endpoints
                .Select(endpoint => QuerySingleSafeAsync(endpoint, request, raceCts.Token))
                .ToList();

            DnsMessage? fallbackServFail = null;

            while (tasks.Count > 0)
            {
                var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
                tasks.Remove(finished);

                var resp = await finished.ConfigureAwait(false);
                if (resp is not null && resp.ReturnCode != ReturnCode.ServerFailure)
                {
                    await raceCts.CancelAsync().ConfigureAwait(false);
                    return resp;
                }

                fallbackServFail ??= resp;
            }

            return fallbackServFail;
        }

        private async Task<DnsMessage?> QuerySingleSafeAsync(
            DnsUpstreamEndpoint endpoint,
            DnsMessage request,
            CancellationToken cancellationToken)
        {
            try
            {
                return await endpoint.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Parallel upstream '{Upstream}' failed.", endpoint.RawAddress);
                return null;
            }
        }

        private int[] SelectCandidateIndices(int count)
        {
            var indices = Enumerable.Range(0, count).ToArray();

            switch (Strategy)
            {
                case UpstreamSelectionStrategy.RoundRobin:
                {
                    var start = (int)((uint)Interlocked.Increment(ref _roundRobinCounter) % (uint)count);
                    if (start == 0)
                    {
                        return indices;
                    }

                    var rotated = new int[count];
                    for (var i = 0; i < count; i++)
                    {
                        rotated[i] = indices[(start + i) % count];
                    }

                    return rotated;
                }

                case UpstreamSelectionStrategy.Random:
                {
                    Random.Shared.Shuffle(indices);
                    return indices;
                }

                default:
                    return indices;
            }
        }

        private async Task HandleFailureAsync(DnsContext dnsContext, CancellationToken cancellationToken)
        {
            if (Fallback is not null)
            {
                await Fallback.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                return;
            }

            dnsContext.Response = dnsContext.CreateResponse(ReturnCode.ServerFailure);
        }
    }
}
