using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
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
        private const int MaxL1Entries = 131_072;

        private readonly ConcurrentDictionary<DnsCacheStructKey, L1CacheEntry> _l1Cache = new();
        private readonly ConcurrentDictionary<DnsCacheStructKey, HotEntryMeta> _hotTracker = new();
        private readonly Lock _lifecycleLock = new();

        private FusionCache? _cache;
        private FusionCacheEntryOptions? _cachedEntryOptions;
        private CancellationTokenSource? _hotRefreshCts;
        private int _l1Count;
        private int _hotTrackerCount;
        private int _evictingL1;

        [Property(Name = "Min TTL (Seconds)", Description = "Minimum TTL cached for positive answers.")]
        public int MinTtlSeconds { get; set; } = 5;

        [Property(Name = "Max TTL (Seconds)", Description = "Maximum TTL cached for positive answers.")]
        public int MaxTtlSeconds { get; set; } = 86_400;

        [Property(Name = "Optimistic Caching", Description = "Serve stale cached answers immediately while refreshing in the background (FusionCache Fail-Safe).", ShowOnNode = true, Live = true)]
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

        [Property(Name = "L1 Entries", Description = "Current entries stored in the in-memory L1 cache.", ReadOnly = true, ShowOnNode = true)]
        public int L1Entries => Volatile.Read(ref _l1Count);

        [Property(Name = "Hot Keys", Description = "Tracked hot domains eligible for proactive background refresh.", ReadOnly = true, ShowOnNode = true)]
        public int HotKeys => Volatile.Read(ref _hotTrackerCount);

        [NodeAction(Label = "Clear Cache", Description = "Flush all L1, hot-tracker, and L2 FusionCache entries.")]
        public void ClearCache()
        {
            FusionCache? cache;
            lock (_lifecycleLock)
            {
                cache = _cache;
            }

            _l1Cache.Clear();
            _hotTracker.Clear();
            Volatile.Write(ref _l1Count, 0);
            Volatile.Write(ref _hotTrackerCount, 0);
            cache?.Clear(allowFailSafe: false);
            logger.LogInformation("DNS cache cleared manually via node action.");
        }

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

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var request = dnsContext.Request;
            var questions = request?.Questions;
            if (questions is null || questions.Count == 0 || Next is null)
            {
                return Next is not null
                    ? Next.Process(dnsContext, cancellationToken)
                    : ValueTask.CompletedTask;
            }

            var cache = Volatile.Read(ref _cache);
            if (cache is not null)
            {
                var question = questions[0];
                var l1Key = new DnsCacheStructKey(question.Name, question.RecordType, question.RecordClass, request!.IsDnsSecOk);
                if (_l1Cache.TryGetValue(l1Key, out var l1))
                {
                    var now = DateTime.UtcNow;
                    if (now < l1.EagerRefreshAtUtc)
                    {
                        TrackHit(in l1Key, l1.Payload);
                        l1.Payload.Responder(this, dnsContext, question.Name, l1.Payload, now);
                        dnsContext.ResolutionSource = "Cached";
                        dnsContext.SkipCasingRestore = true;
                        return ValueTask.CompletedTask;
                    }
                }
            }

            return ProcessSlowAsync(dnsContext, cancellationToken);
        }

        private async ValueTask ProcessSlowAsync(DnsContext dnsContext, CancellationToken cancellationToken)
        {
            var request = dnsContext.Request!;
            var question = request.Questions[0];

            var cache = Volatile.Read(ref _cache);
            if (cache is null)
            {
                await Init().ConfigureAwait(false);
                cache = Volatile.Read(ref _cache)!;
            }

            var l1Key = new DnsCacheStructKey(question.Name, question.RecordType, question.RecordClass, request.IsDnsSecOk);
            var cacheKey = BuildCacheKey(question.Name, question.RecordType, question.RecordClass, request.IsDnsSecOk);
            var entryOptions = Volatile.Read(ref _cachedEntryOptions) ?? BuildEntryOptions();

            var wasCacheMiss = false;
            DnsMessage? directMissResponse = null;
            try
            {
                var cached = await cache.GetOrSetAsync<CachedDnsPayload>(
                    cacheKey,
                    async (ctx, ct) =>
                    {
                        wasCacheMiss = true;
                        var fetched = await FetchDownstreamAsync(
                            ctx,
                            l1Key,
                            cacheKey,
                            question.Name,
                            null,
                            question.RecordType,
                            question.RecordClass,
                            request.IsDnsSecOk,
                            dnsContext.TransportProtocol,
                            dnsContext.RemoteEndpoint,
                            ct).ConfigureAwait(false);
                        directMissResponse = fetched.DirectResponse;
                        return fetched.Payload;
                    },
                    entryOptions,
                    cancellationToken).ConfigureAwait(false);

                if (!wasCacheMiss)
                {
                    TrackHit(in l1Key, cached);
                    StoreL1IfFresh(in l1Key, cached);
                }

                if (wasCacheMiss && directMissResponse is not null)
                {
                    directMissResponse.TransactionID = request.TransactionID;
                    DnsRecordHelper.RestoreQuestionCasing(request, directMissResponse);
                    dnsContext.Response = directMissResponse;
                }
                else
                {
                    cached.Responder(this, dnsContext, question.Name, cached, DateTime.UtcNow);
                }
                dnsContext.SkipCasingRestore = true;
                dnsContext.ResolutionSource = wasCacheMiss ? "Upstream" : "Cached";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "DNS cache lookup/refresh failed for {Domain}; passing directly downstream.", question.Name);
                await Next!.Process(dnsContext, cancellationToken).ConfigureAwait(false);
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

        private async Task<(CachedDnsPayload Payload, DnsMessage DirectResponse)> FetchDownstreamAsync(
            FusionCacheFactoryExecutionContext<CachedDnsPayload> ctx,
            DnsCacheStructKey l1Key,
            string cacheKey,
            DomainName qName,
            string? normalizedDomainHint,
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
            request.Questions.Add(new DnsQuestion(qName, recordType, recordClass));

            var downstreamCtx = new DnsContext(new QueryReceivedEventArgs(request, protocol, remoteEndpoint))
            {
                Request = request,
            };

            await nextNode.Process(downstreamCtx, cancellationToken).ConfigureAwait(false);

            var response = downstreamCtx.Response;
            if (response is null || response.ReturnCode == ReturnCode.ServerFailure)
            {
                throw new InvalidOperationException("Downstream returned null or ServerFailure.");
            }

            var isNegative = response.ReturnCode == ReturnCode.NxDomain || response.AnswerRecords.Count == 0;
            if (isNegative && !CacheNegativeResponses)
            {
                ctx.Options.Duration = TimeSpan.Zero;
                ctx.Options.IsFailSafeEnabled = false;
                if (_l1Cache.TryRemove(l1Key, out _))
                {
                    Interlocked.Decrement(ref _l1Count);
                }
                return (ToCachedPayload(response, TimeSpan.Zero, 0, int.MaxValue, null, default, default), response);
            }

            int minBound;
            int maxBound;
            int ttlSeconds;
            if (isNegative)
            {
                maxBound = Math.Clamp(NegativeTtlSeconds, 1, Math.Max(1, MaxTtlSeconds));
                minBound = 1;
                ttlSeconds = maxBound;
            }
            else
            {
                minBound = Math.Max(1, MinTtlSeconds);
                maxBound = Math.Max(minBound, MaxTtlSeconds);
                ttlSeconds = ComputeEffectiveTtlSeconds(response, minBound, maxBound);
            }

            var duration = TimeSpan.FromSeconds(ttlSeconds);
            ctx.Options.Duration = duration;

            var payload = ToCachedPayload(response, duration, minBound, maxBound, qName, recordType, recordClass);
            ClampResponseTtls(response, minBound, maxBound);
            if (AutoRefreshHotEnabled)
            {
                UpdateHotMetaOnStore(in l1Key, cacheKey, normalizedDomainHint ?? NormalizeDomainName(qName), payload);
            }
            StoreL1Entry(in l1Key, payload);
            return (payload, response);
        }

        private static int ComputeEffectiveTtlSeconds(DnsMessage response, int minBound, int maxBound)
        {
            var minObserved = int.MaxValue;

            foreach (var r in response.AnswerRecords)
            {
                if (r is not OptRecord && r.TimeToLive < minObserved)
                {
                    minObserved = r.TimeToLive;
                }
            }

            if (minObserved == int.MaxValue)
            {
                return minBound;
            }

            return Math.Clamp(minObserved, minBound, maxBound);
        }

        private static void ClampResponseTtls(DnsMessage response, int minTtl, int maxTtl)
        {
            ClampRecordListTtls(response.AnswerRecords, minTtl, maxTtl);
            ClampRecordListTtls(response.AuthorityRecords, minTtl, maxTtl);
            ClampRecordListTtls(response.AdditionalRecords, minTtl, maxTtl);
        }

        private static void ClampRecordListTtls(List<DnsRecordBase> records, int minTtl, int maxTtl)
        {
            for (var i = 0; i < records.Count; i++)
            {
                var r = records[i];
                if (r is OptRecord)
                {
                    continue;
                }

                var clamped = Math.Clamp(r.TimeToLive, minTtl, maxTtl);
                if (clamped != r.TimeToLive)
                {
                    records[i] = DnsRecordHelper.CloneRecord(r, clamped);
                }
            }
        }

        private static DnsRecordBase[] CloneWithoutOpt(List<DnsRecordBase> records, int minTtl, int maxTtl)
        {
            if (records.Count == 0)
            {
                return [];
            }

            var list = new List<DnsRecordBase>(records.Count);
            foreach (var r in records)
            {
                if (r is OptRecord)
                {
                    continue;
                }

                var clamped = Math.Clamp(r.TimeToLive, minTtl, maxTtl);
                list.Add(DnsRecordHelper.CloneRecord(r, clamped));
            }

            return [.. list];
        }

        private static CachedDnsPayload ToCachedPayload(
            DnsMessage response,
            TimeSpan duration,
            int minTtl,
            int maxTtl,
            DomainName? questionName,
            RecordType recordType,
            RecordClass recordClass)
        {
            var answers = CloneWithoutOpt(response.AnswerRecords, minTtl, maxTtl);
            var authorities = CloneWithoutOpt(response.AuthorityRecords, minTtl, maxTtl);
            var additionals = CloneWithoutOpt(response.AdditionalRecords, minTtl, maxTtl);
            var wireTemplate = duration > TimeSpan.Zero && questionName is not null
                ? CachedWireTemplate.TryCreate(
                    questionName,
                    recordType,
                    recordClass,
                    response.ReturnCode,
                    response.IsAuthoritiveAnswer,
                    answers,
                    authorities,
                    additionals)
                : null;

            return new CachedDnsPayload(
                response.ReturnCode,
                response.IsAuthoritiveAnswer,
                DateTime.UtcNow,
                duration,
                answers,
                authorities,
                additionals,
                wireTemplate,
                wireTemplate is not null ? RespondWireOrFallback : RespondObject);
        }

        private static readonly PayloadResponder RespondObject =
            static (node, dnsContext, questionName, payload, utcNow) =>
            {
                dnsContext.Response = node.MaterializeResponse(dnsContext, questionName, payload, utcNow);
            };

        private static readonly PayloadResponder RespondWireOrFallback =
            static (node, dnsContext, questionName, payload, utcNow) =>
            {
                var request = dnsContext.Request!;
                var template = payload.WireTemplate!;
                var edns = request.EDnsOptions;
                var totalLength = template.BaseLength + (edns is not null ? 11 : 0);
                var maxAllowedLength = dnsContext.TransportProtocol == TransportProtocol.Udp ? 512 : 65535;
                var rawReq = request.RawPacketBytes.Span;

                if (!dnsContext.CanUsePreEncodedResponse
                    || (uint)totalLength > (uint)maxAllowedLength
                    || !template.MatchesQuestionWire(rawReq))
                {
                    dnsContext.Response = node.MaterializeResponse(dnsContext, questionName, payload, utcNow);
                    return;
                }

                var buffer = ArrayPool<byte>.Shared.Rent(totalLength + 2);
                template.WriteResponse(
                    buffer,
                    totalLength,
                    rawReq,
                    payload.StoredAtUtc,
                    payload.EffectiveDuration,
                    node.StaleServedTtlSeconds,
                    utcNow,
                    edns);
                dnsContext.SetPreEncodedResponse(buffer, totalLength);
            };

        private DnsMessage MaterializeResponse(
            DnsContext callerContext,
            DomainName originalQuestionName,
            CachedDnsPayload cached,
            DateTime utcNow)
        {
            var response = callerContext.CreateResponse(cached.ReturnCode);
            response.IsAuthoritiveAnswer = cached.IsAuthoritative;

            var elapsedSeconds = Math.Max(0, (int)(utcNow - cached.StoredAtUtc).TotalSeconds);
            var remainingSeconds = (int)cached.EffectiveDuration.TotalSeconds - elapsedSeconds;
            var isStale = remainingSeconds <= 0;
            var fallbackStaleTtl = Math.Max(1, StaleServedTtlSeconds);

            var answers = cached.AnswerRecords;
            for (var i = 0; i < answers.Length; i++)
            {
                var record = answers[i];
                var nextTtl = isStale ? fallbackStaleTtl : Math.Max(1, record.TimeToLive - elapsedSeconds);
                var overrideName = AreDomainNamesEqualIgnoreCase(record.Name, originalQuestionName)
                    ? originalQuestionName
                    : null;
                response.AnswerRecords.Add(DnsRecordHelper.CloneRecord(record, nextTtl, overrideName));
            }

            var authorities = cached.AuthorityRecords;
            for (var i = 0; i < authorities.Length; i++)
            {
                var record = authorities[i];
                var nextTtl = isStale ? fallbackStaleTtl : Math.Max(1, record.TimeToLive - elapsedSeconds);
                var overrideName = AreDomainNamesEqualIgnoreCase(record.Name, originalQuestionName)
                    ? originalQuestionName
                    : null;
                response.AuthorityRecords.Add(DnsRecordHelper.CloneRecord(record, nextTtl, overrideName));
            }

            var additionals = cached.AdditionalRecords;
            for (var i = 0; i < additionals.Length; i++)
            {
                var record = additionals[i];
                var nextTtl = isStale ? fallbackStaleTtl : Math.Max(1, record.TimeToLive - elapsedSeconds);
                response.AdditionalRecords.Add(DnsRecordHelper.CloneRecord(record, nextTtl));
            }

            return response;
        }

        private void TrackHit(in DnsCacheStructKey key, CachedDnsPayload payload)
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

            if (Volatile.Read(ref _hotTrackerCount) >= Math.Max(16, HotRefreshMaxKeys))
            {
                return;
            }

            var normalizedDomain = NormalizeDomainName(key.Name);
            var cacheKey = BuildCacheKey(key.Name, key.RecordType, key.RecordClass, key.DnsSecOk);
            var refreshDelay = payload.EffectiveDuration * (Math.Clamp(EagerRefreshPercent, 50, 95) / 100.0);
            if (_hotTracker.TryAdd(key, new HotEntryMeta(cacheKey, normalizedDomain, payload.StoredAtUtc + refreshDelay)))
            {
                Interlocked.Increment(ref _hotTrackerCount);
            }
        }

        private void UpdateHotMetaOnStore(
            in DnsCacheStructKey key,
            string cacheKey,
            string normalizedDomain,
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
            else if (Volatile.Read(ref _hotTrackerCount) < Math.Max(16, HotRefreshMaxKeys)
                && _hotTracker.TryAdd(key, new HotEntryMeta(cacheKey, normalizedDomain, refreshAt)))
            {
                Interlocked.Increment(ref _hotTrackerCount);
            }
        }

        private void StoreL1Entry(in DnsCacheStructKey key, CachedDnsPayload payload)
        {
            if (payload.EffectiveDuration <= TimeSpan.Zero)
            {
                if (_l1Cache.TryRemove(key, out _))
                {
                    Interlocked.Decrement(ref _l1Count);
                }
                return;
            }

            var expiresAt = payload.StoredAtUtc + payload.EffectiveDuration;
            if (DateTime.UtcNow >= expiresAt)
            {
                if (_l1Cache.TryRemove(key, out _))
                {
                    Interlocked.Decrement(ref _l1Count);
                }
                return;
            }

            var eagerRefreshAt = EagerRefreshPercent is > 0 and < 100
                ? payload.StoredAtUtc + payload.EffectiveDuration * (EagerRefreshPercent / 100.0)
                : expiresAt;

            var entry = new L1CacheEntry(payload, expiresAt, eagerRefreshAt);
            if (_l1Cache.TryGetValue(key, out _))
            {
                _l1Cache[key] = entry;
                return;
            }

            if (Volatile.Read(ref _l1Count) >= MaxL1Entries)
            {
                EvictL1IfNeeded();
            }

            if (_l1Cache.TryAdd(key, entry))
            {
                Interlocked.Increment(ref _l1Count);
            }
            else
            {
                _l1Cache[key] = entry;
            }
        }

        private void StoreL1IfFresh(in DnsCacheStructKey key, CachedDnsPayload payload)
        {
            if (payload.EffectiveDuration <= TimeSpan.Zero)
            {
                return;
            }

            var eagerRefreshAt = EagerRefreshPercent is > 0 and < 100
                ? payload.StoredAtUtc + payload.EffectiveDuration * (EagerRefreshPercent / 100.0)
                : payload.StoredAtUtc + payload.EffectiveDuration;

            if (DateTime.UtcNow < eagerRefreshAt)
            {
                StoreL1Entry(in key, payload);
            }
        }

        private void EvictL1IfNeeded()
        {
            if (Interlocked.CompareExchange(ref _evictingL1, 1, 0) != 0)
            {
                return;
            }

            try
            {
                var now = DateTime.UtcNow;
                var removed = 0;
                const int targetRemovals = MaxL1Entries / 8;

                foreach (var kvp in _l1Cache)
                {
                    if (now >= kvp.Value.ExpiresAtUtc && _l1Cache.TryRemove(kvp.Key, out _))
                    {
                        Interlocked.Decrement(ref _l1Count);
                        removed++;
                        if (removed >= targetRemovals)
                        {
                            return;
                        }
                    }
                }

                if (Volatile.Read(ref _l1Count) >= MaxL1Entries)
                {
                    foreach (var kvp in _l1Cache)
                    {
                        if (_l1Cache.TryRemove(kvp.Key, out _))
                        {
                            Interlocked.Decrement(ref _l1Count);
                            removed++;
                            if (removed >= targetRemovals)
                            {
                                return;
                            }
                        }
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _evictingL1, 0);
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

                        var l1Key = kvp.Key;
                        var meta = kvp.Value;
                        if (meta.Hits < threshold || now < meta.RefreshAtUtc)
                        {
                            continue;
                        }

                        try
                        {
                            var refreshed = await cache.GetOrSetAsync<CachedDnsPayload>(
                                meta.CacheKey,
                                async (ctx, ct) =>
                                {
                                    var fetched = await FetchDownstreamAsync(
                                        ctx,
                                        l1Key,
                                        meta.CacheKey,
                                        l1Key.Name,
                                        meta.NormalizedDomain,
                                        l1Key.RecordType,
                                        l1Key.RecordClass,
                                        l1Key.DnsSecOk,
                                        TransportProtocol.Udp,
                                        null,
                                        ct).ConfigureAwait(false);
                                    return fetched.Payload;
                                },
                                options => options
                                    .SetDuration(TimeSpan.FromSeconds(Math.Clamp(MinTtlSeconds, 1, 3600)))
                                    .SetFailSafe(OptimisticEnabled),
                                cancellationToken).ConfigureAwait(false);

                            StoreL1Entry(in l1Key, refreshed);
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
                            logger.LogDebug(ex, "Proactive hot cache refresh failed for {Key}.", meta.CacheKey);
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
            _l1Cache.Clear();
            _hotTracker.Clear();
            Volatile.Write(ref _l1Count, 0);
            Volatile.Write(ref _hotTrackerCount, 0);
        }

        private static bool AreDomainNamesEqualIgnoreCase(DomainName left, DomainName right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            var leftLabels = left.Labels;
            var rightLabels = right.Labels;
            if (leftLabels.Length != rightLabels.Length)
            {
                return false;
            }

            for (var i = 0; i < leftLabels.Length; i++)
            {
                if (!string.Equals(leftLabels[i], rightLabels[i], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private static string NormalizeDomainName(DomainName name)
        {
            var labels = name.Labels;
            if (labels.Length == 0)
            {
                return string.Empty;
            }

            var totalLen = labels.Length - 1;
            for (var i = 0; i < labels.Length; i++)
            {
                totalLen += labels[i].Length;
            }

            return string.Create(totalLen, labels, static (dst, lbls) =>
            {
                var pos = 0;
                for (var i = 0; i < lbls.Length; i++)
                {
                    if (i > 0)
                    {
                        dst[pos++] = '.';
                    }

                    var src = lbls[i].AsSpan();
                    for (var j = 0; j < src.Length; j++)
                    {
                        var c = src[j];
                        dst[pos++] = c is >= 'A' and <= 'Z' ? (char)(c | 0x20) : char.ToLowerInvariant(c);
                    }
                }
            });
        }

        private static string BuildCacheKey(DomainName name, RecordType type, RecordClass recordClass, bool dnsSecOk)
        {
            return $"{NormalizeDomainName(name)}|{(int)type}|{(int)recordClass}|{(dnsSecOk ? 1 : 0)}";
        }

        private readonly struct DnsCacheStructKey : IEquatable<DnsCacheStructKey>
        {
            public readonly DomainName Name;
            public readonly RecordType RecordType;
            public readonly RecordClass RecordClass;
            public readonly bool DnsSecOk;
            private readonly int _hashCode;

            public DnsCacheStructKey(DomainName name, RecordType recordType, RecordClass recordClass, bool dnsSecOk)
            {
                Name = name;
                RecordType = recordType;
                RecordClass = recordClass;
                DnsSecOk = dnsSecOk;

                var hc = new HashCode();
                hc.Add((int)recordType);
                hc.Add((int)recordClass);
                hc.Add(dnsSecOk);

                var labels = name.Labels;
                for (var i = 0; i < labels.Length; i++)
                {
                    hc.Add(StringComparer.OrdinalIgnoreCase.GetHashCode(labels[i]));
                }

                _hashCode = hc.ToHashCode();
            }

            public bool Equals(DnsCacheStructKey other) =>
                _hashCode == other._hashCode
                && RecordType == other.RecordType
                && RecordClass == other.RecordClass
                && DnsSecOk == other.DnsSecOk
                && AreDomainNamesEqualIgnoreCase(Name, other.Name);

            public override bool Equals(object? obj) => obj is DnsCacheStructKey other && Equals(other);

            public override int GetHashCode() => _hashCode;
        }

        private sealed class L1CacheEntry(CachedDnsPayload payload, DateTime expiresAtUtc, DateTime eagerRefreshAtUtc)
        {
            public CachedDnsPayload Payload { get; } = payload;
            public DateTime ExpiresAtUtc { get; } = expiresAtUtc;
            public DateTime EagerRefreshAtUtc { get; } = eagerRefreshAtUtc;
        }

        private delegate void PayloadResponder(
            DnsCacheNode node,
            DnsContext dnsContext,
            DomainName questionName,
            CachedDnsPayload payload,
            DateTime utcNow);

        private sealed record CachedDnsPayload(
            ReturnCode ReturnCode,
            bool IsAuthoritative,
            DateTime StoredAtUtc,
            TimeSpan EffectiveDuration,
            DnsRecordBase[] AnswerRecords,
            DnsRecordBase[] AuthorityRecords,
            DnsRecordBase[] AdditionalRecords,
            CachedWireTemplate? WireTemplate,
            PayloadResponder Responder);

        private readonly record struct TtlSlot(int Offset, int OriginalTtl);

        private sealed class CachedWireTemplate
        {
            private readonly byte[] _templateBytes;
            private readonly int _qnameEndOffset;
            private readonly TtlSlot[] _ttlSlots;
            private readonly ushort _baseAdditionalCount;
            private readonly byte _authoritativeMask;
            private readonly byte _rcodeByte;

            public int BaseLength => _templateBytes.Length;

            private CachedWireTemplate(
                byte[] templateBytes,
                int qnameEndOffset,
                TtlSlot[] ttlSlots,
                ushort baseAdditionalCount,
                byte authoritativeMask,
                byte rcodeByte)
            {
                _templateBytes = templateBytes;
                _qnameEndOffset = qnameEndOffset;
                _ttlSlots = ttlSlots;
                _baseAdditionalCount = baseAdditionalCount;
                _authoritativeMask = authoritativeMask;
                _rcodeByte = rcodeByte;
            }

            public bool MatchesQuestionWire(ReadOnlySpan<byte> rawReq)
            {
                var qEnd = _qnameEndOffset;
                if (rawReq.Length < qEnd + 4 || BinaryPrimitives.ReadUInt16BigEndian(rawReq[4..]) != 1)
                {
                    return false;
                }

                // Compare QTYPE + QCLASS (4 bytes right after QNAME) and case-insensitive uncompressed QNAME bytes.
                if (!rawReq.Slice(qEnd, 4).SequenceEqual(_templateBytes.AsSpan(qEnd, 4)))
                {
                    return false;
                }

                return AreWireQNamesEqualIgnoreCase(
                    rawReq.Slice(12, qEnd - 12),
                    _templateBytes.AsSpan(12, qEnd - 12));
            }

            public void WriteResponse(
                byte[] pooledBuffer,
                int totalPayloadLength,
                ReadOnlySpan<byte> rawReq,
                DateTime storedAtUtc,
                TimeSpan effectiveDuration,
                int staleServedTtlSeconds,
                DateTime utcNow,
                OptRecord? edns)
            {
                var msgSpan = pooledBuffer.AsSpan(2, totalPayloadLength);
                var baseLen = _templateBytes.Length;
                _templateBytes.AsSpan().CopyTo(msgSpan);

                // Patch TXID, response flags, and exact client 0x20 QNAME casing.
                msgSpan[0] = rawReq[0];
                msgSpan[1] = rawReq[1];
                msgSpan[2] = (byte)(0x80 | (rawReq[2] & 0x79) | _authoritativeMask);
                msgSpan[3] = (byte)((rawReq[3] & 0x10) | _rcodeByte);
                rawReq.Slice(12, _qnameEndOffset - 12).CopyTo(msgSpan[12..]);

                var elapsedSeconds = Math.Max(0, (int)(utcNow - storedAtUtc).TotalSeconds);
                var isStale = (int)effectiveDuration.TotalSeconds - elapsedSeconds <= 0;
                var fallbackStale = Math.Max(1, staleServedTtlSeconds);
                for (var i = 0; i < _ttlSlots.Length; i++)
                {
                    ref readonly var slot = ref _ttlSlots[i];
                    var ttl = isStale ? fallbackStale : Math.Max(1, slot.OriginalTtl - elapsedSeconds);
                    BinaryPrimitives.WriteInt32BigEndian(msgSpan[slot.Offset..], ttl);
                }

                if (edns is not null)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(msgSpan[10..], (ushort)(_baseAdditionalCount + 1));
                    var opt = msgSpan[baseLen..];
                    opt[0] = 0;
                    opt[1] = 0;
                    opt[2] = 41; // RecordType.Opt
                    BinaryPrimitives.WriteUInt16BigEndian(opt[3..], edns.UdpPayloadSize);
                    opt[5] = 0;
                    opt[6] = edns.Version;
                    BinaryPrimitives.WriteUInt16BigEndian(opt[7..], edns.IsDnsSecOk ? (ushort)0x8000 : (ushort)0);
                    opt[9] = 0;
                    opt[10] = 0;
                }
            }

            public static CachedWireTemplate? TryCreate(
                DomainName questionName,
                RecordType recordType,
                RecordClass recordClass,
                ReturnCode returnCode,
                bool isAuthoritative,
                DnsRecordBase[] answers,
                DnsRecordBase[] authorities,
                DnsRecordBase[] additionals)
            {
                if ((uint)returnCode > 15 || questionName.LabelCount == 0)
                {
                    return null;
                }

                var writer = new WirePacketWriter();
                // 12-byte DNS header
                writer.EnsureCapacity(12);
                writer.WriteUInt16(0); // TXID placeholder
                writer.WriteUInt16(0); // Flags placeholder
                writer.WriteUInt16(1); // QDCOUNT
                writer.WriteUInt16((ushort)answers.Length);
                writer.WriteUInt16((ushort)authorities.Length);
                writer.WriteUInt16((ushort)additionals.Length);

                if (!writer.TryWriteDomainName(questionName))
                {
                    return null;
                }

                var qnameEndOffset = writer.Position;
                writer.WriteUInt16((ushort)recordType);
                writer.WriteUInt16((ushort)recordClass);

                var ttlCount = answers.Length + authorities.Length + additionals.Length;
                var ttlSlots = ttlCount > 0 ? new List<TtlSlot>(ttlCount) : [];

                if (!TryWriteSection(ref writer, answers, questionName, ttlSlots)
                    || !TryWriteSection(ref writer, authorities, questionName, ttlSlots)
                    || !TryWriteSection(ref writer, additionals, questionName, ttlSlots))
                {
                    return null;
                }

                return new CachedWireTemplate(
                    writer.ToArray(),
                    qnameEndOffset,
                    ttlCount > 0 ? [.. ttlSlots] : [],
                    (ushort)additionals.Length,
                    isAuthoritative ? (byte)0x04 : (byte)0x00,
                    (byte)returnCode);
            }

            private static bool TryWriteSection(
                ref WirePacketWriter writer,
                DnsRecordBase[] records,
                DomainName questionName,
                List<TtlSlot> ttlSlots)
            {
                for (var i = 0; i < records.Length; i++)
                {
                    var record = records[i];
                    if (AreDomainNamesEqualIgnoreCase(record.Name, questionName))
                    {
                        writer.WriteUInt16(0xC00C); // Pointer to QNAME at offset 12
                    }
                    else if (!writer.TryWriteDomainName(record.Name))
                    {
                        return false;
                    }

                    writer.WriteUInt16((ushort)record.RecordType);
                    writer.WriteUInt16((ushort)record.RecordClass);
                    ttlSlots.Add(new TtlSlot(writer.Position, record.TimeToLive));
                    writer.WriteInt32(record.TimeToLive);

                    var rdLengthOffset = writer.Position;
                    writer.WriteUInt16(0); // RDLENGTH placeholder
                    var rdataStart = writer.Position;

                    if (!TryWriteRecordData(ref writer, record))
                    {
                        return false;
                    }

                    var rdataLen = writer.Position - rdataStart;
                    if (rdataLen > ushort.MaxValue)
                    {
                        return false;
                    }

                    writer.PatchUInt16(rdLengthOffset, (ushort)rdataLen);
                }

                return true;
            }

            private static bool TryWriteRecordData(ref WirePacketWriter writer, DnsRecordBase record)
            {
                switch (record)
                {
                    case ARecord a:
                        if (a.Address.AddressFamily != AddressFamily.InterNetwork)
                        {
                            return false;
                        }
                        return writer.TryWriteIpAddress(a.Address, 4);

                    case AaaaRecord aaaa:
                        if (aaaa.Address.AddressFamily != AddressFamily.InterNetworkV6)
                        {
                            return false;
                        }
                        return writer.TryWriteIpAddress(aaaa.Address, 16);

                    case CNameRecord cname:
                        return writer.TryWriteDomainName(cname.CanonicalName);

                    case PtrRecord ptr:
                        return writer.TryWriteDomainName(ptr.PointerDomainName);

                    case NsRecord ns:
                        return writer.TryWriteDomainName(ns.NameServer);

                    case MxRecord mx:
                        writer.WriteUInt16(mx.Preference);
                        return writer.TryWriteDomainName(mx.ExchangeDomainName);

                    case TxtRecord txt:
                        foreach (var part in txt.TextParts)
                        {
                            if (!writer.TryWriteTextString(part))
                            {
                                return false;
                            }
                        }
                        return true;

                    case UnknownRecord { RecordType: RecordType.Txt } unkTxt:
                    {
                        var rawData = unkTxt.RecordData;
                        if (rawData is null || rawData.Length == 0)
                        {
                            return writer.TryWriteTextString(string.Empty);
                        }

                        writer.EnsureCapacity(rawData.Length);
                        rawData.AsSpan().CopyTo(writer.BufferSpanAtPosition(rawData.Length));
                        writer.Position += rawData.Length;
                        return true;
                    }

                    case SoaRecord soa:
                        if (!writer.TryWriteDomainName(soa.MasterName)
                            || !writer.TryWriteDomainName(soa.ResponsibleName))
                        {
                            return false;
                        }
                        writer.WriteUInt32(soa.SerialNumber);
                        writer.WriteInt32(soa.RefreshInterval);
                        writer.WriteInt32(soa.RetryInterval);
                        writer.WriteInt32(soa.ExpireInterval);
                        writer.WriteInt32(soa.NegativeCachingTTL);
                        return true;

                    default:
                        return false;
                }
            }

            private static bool AreWireQNamesEqualIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
                Ascii.EqualsIgnoreCase(a, b);
        }

        private struct WirePacketWriter
        {
            private byte[] _buffer;
            public int Position;

            public WirePacketWriter()
            {
                _buffer = new byte[512];
                Position = 0;
            }

            public void EnsureCapacity(int additional)
            {
                var required = Position + additional;
                if (required > _buffer.Length)
                {
                    Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, required));
                }
            }

            public void WriteUInt16(ushort value)
            {
                EnsureCapacity(2);
                BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(Position), value);
                Position += 2;
            }

            public void WriteUInt32(uint value)
            {
                EnsureCapacity(4);
                BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(Position), value);
                Position += 4;
            }

            public void WriteInt32(int value)
            {
                EnsureCapacity(4);
                BinaryPrimitives.WriteInt32BigEndian(_buffer.AsSpan(Position), value);
                Position += 4;
            }

            public readonly void PatchUInt16(int offset, ushort value)
            {
                BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(offset), value);
            }

            public bool TryWriteIpAddress(System.Net.IPAddress address, int byteLength)
            {
                EnsureCapacity(byteLength);
                if (!address.TryWriteBytes(_buffer.AsSpan(Position, byteLength), out var written) || written != byteLength)
                {
                    return false;
                }

                Position += written;
                return true;
            }

            public bool TryWriteDomainName(DomainName name)
            {
                var labels = name.Labels;
                var totalWireLen = 1;
                for (var i = 0; i < labels.Length; i++)
                {
                    var label = labels[i];
                    var byteCount = Encoding.UTF8.GetByteCount(label);
                    if (byteCount is <= 0 or > 63)
                    {
                        return false;
                    }

                    totalWireLen += 1 + byteCount;
                    if (totalWireLen > 255)
                    {
                        return false;
                    }

                    EnsureCapacity(1 + byteCount);
                    _buffer[Position++] = (byte)byteCount;
                    Encoding.UTF8.GetBytes(label, _buffer.AsSpan(Position, byteCount));
                    Position += byteCount;
                }

                EnsureCapacity(1);
                _buffer[Position++] = 0;
                return true;
            }

            public bool TryWriteTextString(string text)
            {
                var byteCount = Encoding.UTF8.GetByteCount(text);
                if (byteCount > 255)
                {
                    return false;
                }

                EnsureCapacity(1 + byteCount);
                _buffer[Position++] = (byte)byteCount;
                if (byteCount > 0)
                {
                    Encoding.UTF8.GetBytes(text, _buffer.AsSpan(Position, byteCount));
                    Position += byteCount;
                }

                return true;
            }

            public readonly Span<byte> BufferSpanAtPosition(int length) => _buffer.AsSpan(Position, length);

            public readonly byte[] ToArray() => _buffer.AsSpan(0, Position).ToArray();
        }

        private sealed class HotEntryMeta(
            string cacheKey,
            string normalizedDomain,
            DateTime refreshAtUtc)
        {
            private int _hits = 1;

            public string CacheKey { get; } = cacheKey;
            public string NormalizedDomain { get; } = normalizedDomain;
            public DateTime RefreshAtUtc { get; set; } = refreshAtUtc;

            public int Hits => Volatile.Read(ref _hits);

            public void IncrementHits() => Interlocked.Increment(ref _hits);
        }
    }
}
