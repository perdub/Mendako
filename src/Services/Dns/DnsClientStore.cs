using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Mendako.Dns;
using Mendako.Models;
using Mendako.Repositories;
using Microsoft.EntityFrameworkCore;
using ZiggyCreatures.Caching.Fusion;

namespace Mendako.Services
{
    public sealed class DnsClientStore(
        IServiceProvider serviceProvider,
        ILogger<DnsClientStore> logger,
        RuntimeMetricsState? metricsState = null) : IHostedService, IDisposable
    {
        public const string BaseDomainsSettingKey = "dns_client_base_domains";

        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        private readonly SemaphoreSlim _reloadLock = new(1, 1);
        private readonly ConcurrentDictionary<Guid, ClientRuntimeStats> _runtimeStats = new();
        private readonly FusionCache _cache = new(new FusionCacheOptions
        {
            DefaultEntryOptions = new FusionCacheEntryOptions
            {
                Duration = TimeSpan.FromSeconds(60),
                IsFailSafeEnabled = true,
                FailSafeMaxDuration = TimeSpan.FromMinutes(10),
                FailSafeThrottleDuration = TimeSpan.FromSeconds(5),
            },
            EnableSyncEventHandlersExecution = false,
        });

        private CompiledClientCatalog _catalog = CompiledClientCatalog.Empty;
        private long _catalogVersion;

        public IReadOnlyList<string> GetAllClientNames() =>
            Volatile.Read(ref _catalog).OrderedNames;

        public IReadOnlyList<string> GetBaseDomains() =>
            Volatile.Read(ref _catalog).BaseDomains;

        public async ValueTask<DnsClientIdentity?> ResolveClientAsync(
            string? requestToken,
            string? requestHost,
            IPAddress? remoteIp,
            int cacheTtlSeconds = 60,
            bool includeDisabled = false,
            CancellationToken cancellationToken = default)
        {
            var normToken = NormalizeToken(requestToken);
            var normHost = NormalizeHost(requestHost);
            var canonicalIp = NormalizeIp(remoteIp);

            if (normToken is null && normHost is null && canonicalIp is null)
            {
                return null;
            }

            var catalog = Volatile.Read(ref _catalog);
            if (catalog.IsEmpty)
            {
                return null;
            }

            var version = Interlocked.Read(ref _catalogVersion);
            var cacheKey = $"{version}|{normToken ?? string.Empty}|{normHost ?? string.Empty}|{canonicalIp?.ToString() ?? string.Empty}";
            var ttl = TimeSpan.FromSeconds(Math.Clamp(cacheTtlSeconds, 1, 86_400));

            var cached = await _cache.GetOrSetAsync<CachedClientMatch>(
                cacheKey,
                _ => Task.FromResult(new CachedClientMatch(
                    ResolveFromCatalog(catalog, normToken, normHost, canonicalIp))),
                new FusionCacheEntryOptions
                {
                    Duration = ttl,
                    IsFailSafeEnabled = true,
                    FailSafeMaxDuration = TimeSpan.FromMinutes(5),
                },
                cancellationToken).ConfigureAwait(false);

            var identity = cached.Identity;
            if (identity is null)
            {
                return null;
            }

            if (!includeDisabled && !identity.Enabled)
            {
                return null;
            }

            if (metricsState?.IsEnabled ?? true)
            {
                RecordMatch(identity.Id, canonicalIp, identity.MatchedBy);
            }
            return identity;
        }

        public bool TryGetRuntimeStats(
            Guid clientId,
            out DateTime? lastSeenUtc,
            out string? lastSeenIp,
            out string? lastMatchedBy,
            out long queriesCount)
        {
            if (_runtimeStats.TryGetValue(clientId, out var stats))
            {
                lastSeenUtc = stats.LastSeenUtc;
                lastSeenIp = stats.LastSeenIp;
                lastMatchedBy = stats.LastMatchedBy;
                queriesCount = stats.QueriesCount;
                return true;
            }

            lastSeenUtc = null;
            lastSeenIp = null;
            lastMatchedBy = null;
            queriesCount = 0;
            return false;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return ReloadFromDbAsync(cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task ReloadFromDbAsync(CancellationToken cancellationToken = default)
        {
            await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var scope = serviceProvider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();

                var entities = await db.DnsClients
                    .AsNoTracking()
                    .OrderBy(c => c.Name)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var baseDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var baseSetting = await db.Settings
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Key == BaseDomainsSettingKey, cancellationToken)
                    .ConfigureAwait(false);

                foreach (var entry in DeserializeStringList(baseSetting?.Value))
                {
                    var norm = NormalizeHost(entry);
                    if (norm is not null)
                    {
                        baseDomains.Add(norm);
                    }
                }

                var zoneNames = await db.DnsZones
                    .AsNoTracking()
                    .Where(z => z.Enabled)
                    .Select(z => z.Name)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                foreach (var zone in zoneNames)
                {
                    var norm = NormalizeHost(zone);
                    if (norm is not null)
                    {
                        baseDomains.Add(norm);
                    }
                }

                var byToken = new Dictionary<string, ClientRecord>(StringComparer.OrdinalIgnoreCase);
                var byDomain = new Dictionary<string, ClientRecord>(StringComparer.OrdinalIgnoreCase);
                var cidrRules = new List<CidrRule>();
                var orderedNames = new List<string>(entities.Count);

                foreach (var entity in entities)
                {
                    orderedNames.Add(entity.Name);
                    var tokens = DeserializeStringList(entity.TokensJson);
                    var domains = DeserializeStringList(entity.DomainsJson);
                    var cidrs = DeserializeStringList(entity.AllowedCidrsJson);
                    var tags = DeserializeStringList(entity.TagsJson);

                    var record = new ClientRecord(
                        entity.Id,
                        entity.Name,
                        entity.Enabled,
                        entity.AllowSniProxyAccess,
                        tokens,
                        domains,
                        cidrs,
                        tags);

                    foreach (var token in tokens)
                    {
                        var t = NormalizeToken(token);
                        if (t is not null && !byToken.ContainsKey(t))
                        {
                            byToken[t] = record;
                        }
                    }

                    foreach (var domain in domains)
                    {
                        var d = NormalizeHost(domain);
                        if (d is not null && !byDomain.ContainsKey(d))
                        {
                            byDomain[d] = record;
                        }
                    }

                    foreach (var rawCidr in cidrs)
                    {
                        if (TryParseNetwork(rawCidr, out var network))
                        {
                            cidrRules.Add(new CidrRule(rawCidr, network, record));
                        }
                    }
                }

                var compiled = new CompiledClientCatalog(
                    entities.Count == 0,
                    byToken.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                    byDomain.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                    [.. cidrRules.OrderByDescending(r => r.Network.PrefixLength)],
                    [.. baseDomains.OrderBy(d => d, StringComparer.OrdinalIgnoreCase)],
                    [.. orderedNames]);

                Interlocked.Exchange(ref _catalog, compiled);
                Interlocked.Increment(ref _catalogVersion);

                logger.LogDebug("DnsClientStore loaded {Count} client(s).", entities.Count);
            }
            finally
            {
                _reloadLock.Release();
            }
        }

        public void Dispose()
        {
            _reloadLock.Dispose();
            _cache.Dispose();
        }

        private static DnsClientIdentity? ResolveFromCatalog(
            CompiledClientCatalog catalog,
            string? token,
            string? host,
            IPAddress? remoteIp)
        {
            if (token is not null && catalog.ByToken.TryGetValue(token, out var byToken))
            {
                return ToIdentity(byToken, "token", token);
            }

            if (host is not null)
            {
                if (catalog.ByDomain.TryGetValue(host, out var byDomain))
                {
                    return ToIdentity(byDomain, "domain", host);
                }

                var firstDot = host.IndexOf('.');
                if (firstDot > 0 && firstDot < host.Length - 1)
                {
                    var label = host[..firstDot];
                    var suffix = host[(firstDot + 1)..];
                    var matchesBase = catalog.BaseDomains.Contains(suffix, StringComparer.OrdinalIgnoreCase);
                    var looksLikeSubdomain = suffix.Contains('.', StringComparison.Ordinal);

                    if ((matchesBase || looksLikeSubdomain)
                        && catalog.ByToken.TryGetValue(label, out var bySubdomain))
                    {
                        return ToIdentity(bySubdomain, "subdomain", label);
                    }
                }
            }

            if (remoteIp is not null)
            {
                foreach (var rule in catalog.CidrRules)
                {
                    if (rule.Network.Contains(remoteIp))
                    {
                        return ToIdentity(rule.Client, "cidr", rule.RawCidr);
                    }
                }
            }

            return null;
        }

        private static DnsClientIdentity ToIdentity(ClientRecord client, string matchedBy, string? matchedKey) =>
            new(
                client.Id,
                client.Name,
                client.Enabled,
                client.AllowSniProxyAccess,
                client.Tokens,
                client.Domains,
                client.AllowedCidrs,
                client.Tags,
                matchedBy,
                matchedKey);

        private void RecordMatch(Guid clientId, IPAddress? remoteIp, string matchedBy)
        {
            var now = DateTime.UtcNow;
            var ipStr = remoteIp?.ToString();
            _runtimeStats.AddOrUpdate(
                clientId,
                _ => new ClientRuntimeStats(now, ipStr, matchedBy, 1),
                (_, prev) => new ClientRuntimeStats(
                    now,
                    ipStr ?? prev.LastSeenIp,
                    matchedBy,
                    prev.QueriesCount + 1));
        }

        public static string? NormalizeToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            return raw.Trim().ToLowerInvariant();
        }

        public static string? NormalizeHost(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var s = raw.Trim();
            if (s.StartsWith('['))
            {
                var closeIdx = s.IndexOf(']');
                if (closeIdx > 1)
                {
                    s = s[1..closeIdx];
                }
            }
            else
            {
                var colonIdx = s.IndexOf(':');
                if (colonIdx > 0 && s.IndexOf(':', colonIdx + 1) < 0)
                {
                    s = s[..colonIdx];
                }
            }

            s = s.TrimEnd('.').ToLowerInvariant();
            return string.IsNullOrEmpty(s) ? null : s;
        }

        private static IPAddress? NormalizeIp(IPAddress? ip)
        {
            if (ip is null)
            {
                return null;
            }

            return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        }

        internal static bool TryParseNetwork(string? raw, out IPNetwork network)
        {
            network = default;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var trimmed = raw.Trim();
            if (IPNetwork.TryParse(trimmed, out var parsedNet))
            {
                network = parsedNet;
                return true;
            }

            if (IPAddress.TryParse(trimmed, out var ip))
            {
                var canonical = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
                var prefix = canonical.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
                network = new IPNetwork(canonical, prefix);
                return true;
            }

            return false;
        }

        internal static IReadOnlyList<string> DeserializeStringList(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<string>>(json, JsonOptions) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }

        private sealed record CachedClientMatch(DnsClientIdentity? Identity);

        private sealed record ClientRecord(
            Guid Id,
            string Name,
            bool Enabled,
            bool AllowSniProxyAccess,
            IReadOnlyList<string> Tokens,
            IReadOnlyList<string> Domains,
            IReadOnlyList<string> AllowedCidrs,
            IReadOnlyList<string> Tags);

        private sealed record CidrRule(
            string RawCidr,
            IPNetwork Network,
            ClientRecord Client);

        private sealed record ClientRuntimeStats(
            DateTime LastSeenUtc,
            string? LastSeenIp,
            string LastMatchedBy,
            long QueriesCount);

        private sealed record CompiledClientCatalog(
            bool IsEmpty,
            FrozenDictionary<string, ClientRecord> ByToken,
            FrozenDictionary<string, ClientRecord> ByDomain,
            IReadOnlyList<CidrRule> CidrRules,
            IReadOnlyList<string> BaseDomains,
            IReadOnlyList<string> OrderedNames)
        {
            public static CompiledClientCatalog Empty { get; } = new(
                true,
                FrozenDictionary<string, ClientRecord>.Empty,
                FrozenDictionary<string, ClientRecord>.Empty,
                [],
                [],
                []);
        }
    }
}
