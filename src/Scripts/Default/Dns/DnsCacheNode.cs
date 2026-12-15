using System.Collections.Concurrent;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using ZiggyCreatures.Caching.Fusion;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// DNS response cache backed by <see cref="FusionCache"/> supporting per-record adaptive TTL,
    /// AdGuard-style optimistic fail-safe (instant stale response + background refresh), eager refresh,
    /// stampede protection, 0x20 casing preservation, and proactive background refresh for hot domains.
    /// </summary>
    [ScriptNode(Name = "DNS Cache (FusionCache)", Category = "Resolvers", Description = "Caches DNS responses by TTL with AdGuard-style optimistic fail-safe, eager refresh, and hot-domain background updates.")]
    public sealed class DnsCacheNode(ILogger<DnsCacheNode> logger) : DnsScript
    {
        private readonly ConcurrentDictionary<string, HotEntryMeta> _hotTracker = new(StringComparer.Ordinal);
        private readonly Lock _lifecycleLock = new();

        private FusionCache? _cache;
        private FusionCacheEntryOptions? _cachedEntryOptions;
        private CancellationTokenSource? _hotRefreshCts;

        [Property(Name = "Min TTL (Seconds)", Description = "Minimum TTL cached for positive answers.")]
        public int MinTtlSeconds { get; set; } = 5;

        [Property(Name = "Max TTL (Seconds)", Description = "Maximum TTL cached for positive answers.")]
        public int MaxTtlSeconds { get; set; } = 86_400;

        [Property(Name = "Optimistic Caching", Description = "Serve stale cached answers immediately while refreshing in the background (FusionCache Fail-Safe).")]
        public bool OptimisticEnabled { get; set; } = true;

        [Property(Name = "Stale Max Duration (Minutes)", Description = "Maximum time stale entries remain eligible for optimistic fail-safe fallback.")]
        public int StaleMaxDurationMinutes { get; set; } = 1440;

        [Property(Name = "Stale Response TTL (Seconds)", Description = "TTL returned to clients when serving an optimistic stale entry.")]
        public int StaleServedTtlSeconds { get; set; } = 5;

        [Property(Name = "Eager Refresh (%)", Description = "Start background refresh on hit once this percentage of TTL has elapsed (0 = disabled, e.g. 85).")]
        public int EagerRefreshPercent { get; set; } = 85;

        [Property(Name = "Proactive Hot Refresh", Description = "Periodically refresh frequently queried hot domains in the background before they expire.")]
        public bool AutoRefreshHotEnabled { get; set; } = true;

        [Property(Name = "Hot Threshold (Hits)", Description = "Minimum hits required before a key qualifies for proactive hot refresh.")]
        public int HotThresholdHits { get; set; } = 5;

        [Property(Name = "Hot Refresh Max Keys", Description = "Maximum tracked hot entries for proactive background refresh.")]
        public int HotRefreshMaxKeys { get; set; } = 256;

        [Property(Name = "Cache Negative Responses", Description = "Cache NXDOMAIN / empty NoError responses using Negative TTL.")]
        public bool CacheNegativeResponses { get; set; } = true;

        [Property(Name = "Negative TTL (Seconds)", Description = "TTL for cached NXDOMAIN / empty NoError responses.")]
        public int NegativeTtlSeconds { get; set; } = 30;

        public override ValueTask Init()
        {
            StopCache();

            var defaultEntryOptions = BuildEntryOptions();
            var options = new FusionCacheOptions
            {
                DefaultEntryOptions = defaultEntryOptions,
                EnableSyncEventHandlersExecution = false,
            };

            var cache = new FusionCache(options);
            var cts = new CancellationTokenSource();

            lock (_lifecycleLock)
            {
                _cachedEntryOptions = defaultEntryOptions;
                _cache = cache;
                _hotRefreshCts = cts;
                if (AutoRefreshHotEnabled && Next is not null)
                {
                    _ = RunHotRefreshLoopAsync(cache, cts.Token);
                }
            }

            return ValueTask.CompletedTask;
        }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var question = dnsContext.Request?.Questions.FirstOrDefault();
            if (question is null || Next is null)
            {
                if (Next is not null)
                {
                    await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            var cache = Volatile.Read(ref _cache);
            if (cache is null)
            {
                await Init().ConfigureAwait(false);
                cache = Volatile.Read(ref _cache)!;
            }

            var normalizedDomain = dnsContext.NormalizedDomain;
            var cacheKey = BuildCacheKey(normalizedDomain, question.RecordType, question.RecordClass, dnsContext.Request.IsDnsSecOk);
            var entryOptions = Volatile.Read(ref _cachedEntryOptions) ?? BuildEntryOptions();

            try
            {
                var cached = await cache.GetOrSetAsync<CachedDnsPayload>(
                    cacheKey,
                    (ctx, ct) => FetchDownstreamAsync(
                        ctx,
                        cacheKey,
                        normalizedDomain,
                        question.RecordType,
                        question.RecordClass,
                        dnsContext.Request.IsDnsSecOk,
                        dnsContext.TransportProtocol,
                        dnsContext.RemoteEndpoint,
                        ct),
                    entryOptions,
                    cancellationToken).ConfigureAwait(false);

                TrackHit(cacheKey, normalizedDomain, question.RecordType, question.RecordClass, dnsContext.Request.IsDnsSecOk, cached);

                dnsContext.Response = MaterializeResponse(dnsContext, normalizedDomain, question.Name, cached);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "DNS cache lookup/refresh failed for {Domain}; passing directly downstream.", normalizedDomain);
                await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopCache();
            }

            base.Dispose(disposing);
        }

        private FusionCacheEntryOptions BuildEntryOptions()
        {
            var defaultDuration = TimeSpan.FromSeconds(Math.Clamp(MinTtlSeconds, 1, 3600));
            var options = new FusionCacheEntryOptions(defaultDuration)
            {
                IsFailSafeEnabled = OptimisticEnabled,
                FailSafeMaxDuration = TimeSpan.FromMinutes(Math.Clamp(StaleMaxDurationMinutes, 1, 43_200)),
                FailSafeThrottleDuration = TimeSpan.FromSeconds(5),
                AllowTimedOutFactoryBackgroundCompletion = true,
            };

            if (OptimisticEnabled)
            {
                options.FactorySoftTimeout = TimeSpan.Zero;
            }

            if (EagerRefreshPercent is > 0 and < 100)
            {
                options.EagerRefreshThreshold = EagerRefreshPercent / 100f;
            }

            return options;
        }

        private async Task<CachedDnsPayload> FetchDownstreamAsync(
            FusionCacheFactoryExecutionContext<CachedDnsPayload> ctx,
            string cacheKey,
            string normalizedDomain,
            RecordType recordType,
            RecordClass recordClass,
            bool dnsSecOk,
            TransportProtocol protocol,
            System.Net.IPEndPoint? remoteEndpoint,
            CancellationToken cancellationToken)
        {
            var nextNode = Next ?? throw new InvalidOperationException("DnsCacheNode requires Next node.");

            var request = new DnsMessage
            {
                IsRecursionDesired = true,
                IsDnsSecOk = dnsSecOk,
            };
            var qName = string.IsNullOrEmpty(normalizedDomain) ? DomainName.Root : DomainName.Parse(normalizedDomain);
            request.Questions.Add(new DnsQuestion(qName, recordType, recordClass));

            var downstreamCtx = new DnsContext(new QueryReceivedEventArgs(request, protocol, remoteEndpoint))
            {
                Request = request,
            };

            await nextNode.Process(downstreamCtx, cancellationToken).ConfigureAwait(false);

            var response = downstreamCtx.Response;
            if (response is null || response.ReturnCode == ReturnCode.ServerFailure)
            {
                return ctx.Fail("Downstream returned null or ServerFailure.");
            }

            var isNegative = response.ReturnCode == ReturnCode.NxDomain || response.AnswerRecords.Count == 0;
            if (isNegative && !CacheNegativeResponses)
            {
                ctx.Options.Duration = TimeSpan.Zero;
                return ToCachedPayload(response, TimeSpan.Zero);
            }

            var ttlSeconds = isNegative
                ? Math.Clamp(NegativeTtlSeconds, 1, Math.Max(1, MaxTtlSeconds))
                : ComputeEffectiveTtlSeconds(response);

            var duration = TimeSpan.FromSeconds(ttlSeconds);
            ctx.Options.Duration = duration;

            var payload = ToCachedPayload(response, duration);
            UpdateHotMetaOnStore(cacheKey, normalizedDomain, recordType, recordClass, dnsSecOk, payload);
            return payload;
        }

        private int ComputeEffectiveTtlSeconds(DnsMessage response)
        {
            var minObserved = int.MaxValue;

            foreach (var r in response.AnswerRecords)
            {
                if (r is not OptRecord && r.TimeToLive < minObserved)
                {
                    minObserved = r.TimeToLive;
                }
            }

            var minBound = Math.Max(1, MinTtlSeconds);
            var maxBound = Math.Max(minBound, MaxTtlSeconds);
            if (minObserved == int.MaxValue)
            {
                return minBound;
            }

            return Math.Clamp(minObserved, minBound, maxBound);
        }

        private static CachedDnsPayload ToCachedPayload(DnsMessage response, TimeSpan duration)
        {
            return new CachedDnsPayload(
                response.ReturnCode,
                response.IsAuthoritiveAnswer,
                DateTime.UtcNow,
                duration,
                CloneWithNormalizedNames(response.AnswerRecords),
                CloneWithNormalizedNames(response.AuthorityRecords),
                CloneWithNormalizedNames(response.AdditionalRecords));
        }

        private static CachedRecord[] CloneWithNormalizedNames(List<DnsRecordBase> records)
        {
            if (records.Count == 0)
            {
                return [];
            }

            var list = new List<CachedRecord>(records.Count);
            foreach (var r in records)
            {
                if (r is OptRecord)
                {
                    continue;
                }

                list.Add(new CachedRecord(
                    DnsRecordHelper.CloneRecord(r, r.TimeToLive),
                    r.Name.ToString().TrimEnd('.').ToLowerInvariant()));
            }

            return [.. list];
        }

        private DnsMessage MaterializeResponse(DnsContext callerContext, string normalizedQuestion, DomainName originalQuestionName, CachedDnsPayload cached)
        {
            var response = callerContext.CreateResponse(cached.ReturnCode);
            response.IsAuthoritiveAnswer = cached.IsAuthoritative;

            var elapsedSeconds = Math.Max(0, (int)(DateTime.UtcNow - cached.StoredAtUtc).TotalSeconds);
            var remainingSeconds = (int)cached.EffectiveDuration.TotalSeconds - elapsedSeconds;
            var isStale = remainingSeconds <= 0;
            var fallbackStaleTtl = Math.Max(1, StaleServedTtlSeconds);

            foreach (var entry in cached.AnswerRecords)
            {
                var nextTtl = isStale ? fallbackStaleTtl : Math.Max(1, entry.Record.TimeToLive - elapsedSeconds);
                var overrideName = string.Equals(entry.NormalizedName, normalizedQuestion, StringComparison.Ordinal)
                    ? originalQuestionName
                    : null;
                response.AnswerRecords.Add(DnsRecordHelper.CloneRecord(entry.Record, nextTtl, overrideName));
            }

            foreach (var entry in cached.AuthorityRecords)
            {
                var nextTtl = isStale ? fallbackStaleTtl : Math.Max(1, entry.Record.TimeToLive - elapsedSeconds);
                response.AuthorityRecords.Add(DnsRecordHelper.CloneRecord(entry.Record, nextTtl));
            }

            foreach (var entry in cached.AdditionalRecords)
            {
                var nextTtl = isStale ? fallbackStaleTtl : Math.Max(1, entry.Record.TimeToLive - elapsedSeconds);
                response.AdditionalRecords.Add(DnsRecordHelper.CloneRecord(entry.Record, nextTtl));
            }

            return response;
        }

        private void TrackHit(
            string key,
            string normalizedDomain,
            RecordType recordType,
            RecordClass recordClass,
            bool dnsSecOk,
            CachedDnsPayload payload)
        {
            if (!AutoRefreshHotEnabled || payload.EffectiveDuration <= TimeSpan.Zero)
            {
                return;
            }

            if (_hotTracker.TryGetValue(key, out var meta))
            {
                meta.IncrementHits();
                return;
            }

            if (_hotTracker.Count >= Math.Max(16, HotRefreshMaxKeys))
            {
                return;
            }

            var refreshDelay = payload.EffectiveDuration * (Math.Clamp(EagerRefreshPercent, 50, 95) / 100.0);
            _hotTracker.TryAdd(key, new HotEntryMeta(normalizedDomain, recordType, recordClass, dnsSecOk, payload.StoredAtUtc + refreshDelay));
        }

        private void UpdateHotMetaOnStore(
            string key,
            string normalizedDomain,
            RecordType recordType,
            RecordClass recordClass,
            bool dnsSecOk,
            CachedDnsPayload payload)
        {
            if (!AutoRefreshHotEnabled || payload.EffectiveDuration <= TimeSpan.Zero)
            {
                return;
            }

            var refreshDelay = payload.EffectiveDuration * (Math.Clamp(EagerRefreshPercent, 50, 95) / 100.0);
            var refreshAt = payload.StoredAtUtc + refreshDelay;

            if (_hotTracker.TryGetValue(key, out var meta))
            {
                meta.RefreshAtUtc = refreshAt;
            }
            else if (_hotTracker.Count < Math.Max(16, HotRefreshMaxKeys))
            {
                _hotTracker.TryAdd(key, new HotEntryMeta(normalizedDomain, recordType, recordClass, dnsSecOk, refreshAt));
            }
        }

        private async Task RunHotRefreshLoopAsync(FusionCache cache, CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    var now = DateTime.UtcNow;
                    var threshold = Math.Max(1, HotThresholdHits);

                    foreach (var kvp in _hotTracker)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }

                        var meta = kvp.Value;
                        if (meta.Hits < threshold || now < meta.RefreshAtUtc)
                        {
                            continue;
                        }

                        try
                        {
                            var refreshed = await cache.GetOrSetAsync<CachedDnsPayload>(
                                kvp.Key,
                                (ctx, ct) => FetchDownstreamAsync(
                                    ctx,
                                    kvp.Key,
                                    meta.NormalizedDomain,
                                    meta.RecordType,
                                    meta.RecordClass,
                                    meta.DnsSecOk,
                                    TransportProtocol.Udp,
                                    null,
                                    ct),
                                options => options
                                    .SetDuration(TimeSpan.FromSeconds(Math.Clamp(MinTtlSeconds, 1, 3600)))
                                    .SetFailSafe(OptimisticEnabled),
                                cancellationToken).ConfigureAwait(false);

                            if (refreshed.EffectiveDuration > TimeSpan.Zero)
                            {
                                var delay = refreshed.EffectiveDuration * (Math.Clamp(EagerRefreshPercent, 50, 95) / 100.0);
                                meta.RefreshAtUtc = refreshed.StoredAtUtc + delay;
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            logger.LogDebug(ex, "Proactive hot cache refresh failed for {Key}.", kvp.Key);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Expected on disposal
            }
        }

        private void StopCache()
        {
            FusionCache? cache;
            CancellationTokenSource? cts;

            lock (_lifecycleLock)
            {
                cache = _cache;
                _cache = null;
                cts = _hotRefreshCts;
                _hotRefreshCts = null;
            }

            if (cts is not null)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore already disposed
                }
                cts.Dispose();
            }

            cache?.Dispose();
            _hotTracker.Clear();
        }

        private static string BuildCacheKey(string normalizedDomain, RecordType type, RecordClass recordClass, bool dnsSecOk)
        {
            return $"{normalizedDomain}|{(int)type}|{(int)recordClass}|{(dnsSecOk ? 1 : 0)}";
        }

        private sealed record CachedRecord(DnsRecordBase Record, string NormalizedName);

        private sealed record CachedDnsPayload(
            ReturnCode ReturnCode,
            bool IsAuthoritative,
            DateTime StoredAtUtc,
            TimeSpan EffectiveDuration,
            CachedRecord[] AnswerRecords,
            CachedRecord[] AuthorityRecords,
            CachedRecord[] AdditionalRecords);

        private sealed class HotEntryMeta(
            string normalizedDomain,
            RecordType recordType,
            RecordClass recordClass,
            bool dnsSecOk,
            DateTime refreshAtUtc)
        {
            private int _hits = 1;

            public string NormalizedDomain { get; } = normalizedDomain;
            public RecordType RecordType { get; } = recordType;
            public RecordClass RecordClass { get; } = recordClass;
            public bool DnsSecOk { get; } = dnsSecOk;
            public DateTime RefreshAtUtc { get; set; } = refreshAtUtc;

            public int Hits => Volatile.Read(ref _hits);

            public void IncrementHits() => Interlocked.Increment(ref _hits);
        }
    }
}
