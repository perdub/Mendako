using System.Collections.Frozen;
using System.Runtime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mendako.Dns.Filtering;
using Mendako.Models;
using Mendako.Utils;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Services
{
    public sealed class DomainListStore : IHostedService, IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private static readonly HttpClient SharedFallbackHttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(30),
        };

        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<DomainListStore> _logger;
        private readonly IHttpClientFactory? _httpClientFactory;
        private readonly string _cacheDirectory;
        private readonly SemaphoreSlim _reloadLock = new(1, 1);

        private CompiledCatalog _catalog = CompiledCatalog.Empty;
        private CancellationTokenSource? _backgroundCts;
        private Task? _backgroundTask;

        public event Action? ListsChanged;

        [ActivatorUtilitiesConstructor]
        public DomainListStore(
            IServiceProvider serviceProvider,
            ILogger<DomainListStore> logger,
            IHttpClientFactory? httpClientFactory = null)
            : this(serviceProvider, logger, httpClientFactory, null)
        {
        }

        public DomainListStore(
            IServiceProvider serviceProvider,
            ILogger<DomainListStore> logger,
            IHttpClientFactory? httpClientFactory,
            string? cacheDirectory)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
            _httpClientFactory = httpClientFactory;
            _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
                ? Path.Combine(AppPaths.DataDirectory, "domain-lists")
                : cacheDirectory;
        }

        public IReadOnlyList<string> GetAllListNames() => Volatile.Read(ref _catalog).OrderedNames;

        public bool IsMatch(string? listNameOrId, ReadOnlySpan<char> domain)
        {
            return ResolveTrie(listNameOrId)?.IsMatch(domain) ?? false;
        }

        public bool IsMatch(string? listNameOrId, ARSoft.Tools.Net.DomainName? domainName)
        {
            return domainName is not null && domainName.LabelCount > 0
                && (ResolveTrie(listNameOrId)?.IsMatch(domainName.Labels) ?? false);
        }

        public bool IsMatch(string? listNameOrId, ARSoft.Tools.Net.Dns.DnsMessage? request)
        {
            var trie = ResolveTrie(listNameOrId);
            if (trie is null || request is null)
            {
                return false;
            }

            var raw = request.RawPacketBytes.Span;
            if (!raw.IsEmpty && trie.TryMatchWirePacket(raw, out var matched))
            {
                return matched;
            }

            var questions = request.Questions;
            return questions.Count > 0 && trie.IsMatch(questions[0].Name.Labels);
        }

        private FlatDomainTrie? ResolveTrie(string? listNameOrId)
        {
            if (string.IsNullOrWhiteSpace(listNameOrId))
            {
                return null;
            }

            var snapshot = Volatile.Read(ref _catalog);
            var key = listNameOrId.Trim();

            if (Guid.TryParse(key, out var id) && snapshot.ById.TryGetValue(id, out var byId))
            {
                return byId.Trie;
            }

            return snapshot.ByName.TryGetValue(key, out var byName) ? byName.Trie : null;
        }

        public bool TryGetRuntimeStats(
            Guid id,
            out int domainCount,
            out DateTime? lastRefreshedAtUtc,
            out string? lastError)
        {
            var snapshot = Volatile.Read(ref _catalog);
            if (snapshot.ById.TryGetValue(id, out var entry))
            {
                domainCount = entry.DomainCount;
                lastRefreshedAtUtc = entry.LastRefreshedAtUtc;
                lastError = entry.LastError;
                return true;
            }

            domainCount = 0;
            lastRefreshedAtUtc = null;
            lastError = null;
            return false;
        }

        public bool TryExportCompiledRules(Guid id, out DomainListExportedRules? exported)
        {
            var snapshot = Volatile.Read(ref _catalog);
            if (snapshot.ById.TryGetValue(id, out var entry))
            {
                exported = entry.ExportedRules;
                return true;
            }

            exported = null;
            return false;
        }

        internal static DomainListExportedRules BuildExportedRules(
            Guid id,
            string name,
            IEnumerable<DomainPattern> patterns)
        {
            var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var suffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var excExact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var excSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in patterns)
            {
                var d = p.Domain?.Trim().Trim('.').ToLowerInvariant();
                if (string.IsNullOrEmpty(d))
                {
                    continue;
                }

                if (p.IsException)
                {
                    if (p.MatchSubdomains)
                    {
                        excSuffixes.Add(d);
                    }
                    else
                    {
                        excExact.Add(d);
                    }
                }
                else if (p.MatchSubdomains)
                {
                    suffixes.Add(d);
                }
                else
                {
                    exact.Add(d);
                }
            }

            return new DomainListExportedRules(
                id,
                name,
                [.. exact],
                [.. suffixes],
                [.. excExact],
                [.. excSuffixes]);
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _backgroundCts = new CancellationTokenSource();
            _backgroundTask = RunBackgroundRefreshLoopAsync(_backgroundCts.Token);
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (_backgroundCts is not null)
            {
                await _backgroundCts.CancelAsync().ConfigureAwait(false);
                if (_backgroundTask is not null)
                {
                    try
                    {
                        await _backgroundTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected on shutdown
                    }
                }

                _backgroundCts.Dispose();
                _backgroundCts = null;
                _backgroundTask = null;
            }
        }

        public void Dispose()
        {
            _backgroundCts?.Cancel();
            _backgroundCts?.Dispose();
            _reloadLock.Dispose();
        }

        public async Task ReloadFromDbAsync(
            bool fetchExternalUrls = false,
            Guid? onlyRefreshListId = null,
            CancellationToken cancellationToken = default)
        {
            await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var scope = _serviceProvider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var entities = await db.DomainLists
                    .OrderBy(l => l.Name)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                Directory.CreateDirectory(_cacheDirectory);

                var parsedEntries = new Dictionary<Guid, ParsedListDefinition>(entities.Count);
                var dbUpdated = false;

                foreach (var entity in entities)
                {
                    var urls = DeserializeStringList(entity.UrlsJson);
                    var domains = DeserializeStringList(entity.DomainsJson);
                    var excludeDomains = DeserializeStringList(entity.ExcludeDomainsJson);
                    var referencedIds = DeserializeGuidList(entity.ReferencedListIdsJson);

                    var ownPatterns = new List<DomainPattern>();
                    ownPatterns.AddRange(DomainListParser.ParseLines(domains, entity.MatchSubdomains, includeExceptions: true));
                    ownPatterns.AddRange(DomainListParser.ParseLines(excludeDomains, entity.MatchSubdomains, includeExceptions: true, forceAsException: true));

                    var shouldFetchThis = fetchExternalUrls
                        && entity.Enabled
                        && urls.Count > 0
                        && (!onlyRefreshListId.HasValue || onlyRefreshListId.Value == entity.Id);

                    var listError = entity.LastError;
                    var listRefreshedAt = entity.LastRefreshedAtUtc;

                    if (entity.Enabled && urls.Count > 0)
                    {
                        var errors = new List<string>();
                        var fetchedAny = false;

                        foreach (var url in urls)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var cachePath = GetCacheFilePath(url);

                            if (shouldFetchThis || !File.Exists(cachePath))
                            {
                                if (shouldFetchThis)
                                {
                                    try
                                    {
                                        var content = await FetchListContentAsync(url, cancellationToken).ConfigureAwait(false);
                                        var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
                                        await File.WriteAllTextAsync(tempPath, content, cancellationToken).ConfigureAwait(false);
                                        File.Move(tempPath, cachePath, overwrite: true);
                                        fetchedAny = true;

                                        using var reader = new StringReader(content);
                                        ownPatterns.AddRange(DomainListParser.ParseReader(reader, entity.MatchSubdomains, includeExceptions: true));
                                        continue;
                                    }
                                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                                    {
                                        throw;
                                    }
                                    catch (Exception ex)
                                    {
                                        _logger.LogWarning(ex, "Failed to download domain list '{Url}' for virtual list '{ListName}'.", url, entity.Name);
                                        errors.Add($"{url}: {ex.Message}");
                                    }
                                }
                            }

                            if (File.Exists(cachePath))
                            {
                                using var reader = File.OpenText(cachePath);
                                ownPatterns.AddRange(DomainListParser.ParseReader(reader, entity.MatchSubdomains, includeExceptions: true));
                            }
                        }

                        if (shouldFetchThis)
                        {
                            listError = errors.Count > 0 ? string.Join(" | ", errors) : null;
                            if (fetchedAny || errors.Count == 0)
                            {
                                listRefreshedAt = DateTime.UtcNow;
                            }
                        }
                    }
                    else if (shouldFetchThis)
                    {
                        listError = null;
                        listRefreshedAt = DateTime.UtcNow;
                    }

                    parsedEntries[entity.Id] = new ParsedListDefinition(
                        entity,
                        ownPatterns,
                        referencedIds,
                        listRefreshedAt,
                        listError);
                }

                var compiledById = new Dictionary<Guid, CompiledDomainList>(entities.Count);
                var compiledByName = new Dictionary<string, CompiledDomainList>(entities.Count, StringComparer.OrdinalIgnoreCase);

                foreach (var entity in entities)
                {
                    var def = parsedEntries[entity.Id];
                    FlatDomainTrie trie;
                    DomainListExportedRules exported;
                    if (!entity.Enabled)
                    {
                        trie = FlatDomainTrie.Empty;
                        exported = new DomainListExportedRules(entity.Id, entity.Name, [], [], [], []);
                    }
                    else
                    {
                        var combined = new List<DomainPattern>();
                        var visiting = new HashSet<Guid>();
                        CollectPatternsRecursive(entity.Id, parsedEntries, combined, visiting);
                        trie = FlatDomainTrie.Build(combined);
                        exported = BuildExportedRules(entity.Id, entity.Name, combined);
                    }

                    if (entity.LastDomainCount != trie.DomainCount
                        || entity.LastRefreshedAtUtc != def.LastRefreshedAtUtc
                        || !string.Equals(entity.LastError, def.LastError, StringComparison.Ordinal))
                    {
                        entity.LastDomainCount = trie.DomainCount;
                        entity.LastRefreshedAtUtc = def.LastRefreshedAtUtc;
                        entity.LastError = def.LastError;
                        dbUpdated = true;
                    }

                    var compiled = new CompiledDomainList(
                        entity.Id,
                        entity.Name,
                        trie,
                        exported,
                        trie.DomainCount,
                        def.LastRefreshedAtUtc,
                        def.LastError);

                    compiledById[entity.Id] = compiled;
                    compiledByName[entity.Name] = compiled;
                }

                if (dbUpdated)
                {
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                var orderedNames = entities.Select(e => e.Name).ToArray();
                Interlocked.Exchange(
                    ref _catalog,
                    new CompiledCatalog(
                        compiledById.ToFrozenDictionary(),
                        compiledByName.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                        orderedNames));

                _logger.LogDebug("DomainListStore rebuilt {Count} virtual domain list(s).", entities.Count);
                if (entities.Count > 0)
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
                }
                ListsChanged?.Invoke();
            }
            finally
            {
                _reloadLock.Release();
            }
        }

        private static void CollectPatternsRecursive(
            Guid id,
            Dictionary<Guid, ParsedListDefinition> defs,
            List<DomainPattern> destination,
            HashSet<Guid> visiting)
        {
            if (!visiting.Add(id))
            {
                return;
            }

            if (defs.TryGetValue(id, out var def) && def.Entity.Enabled)
            {
                destination.AddRange(def.OwnPatterns);
                foreach (var refId in def.ReferencedListIds)
                {
                    CollectPatternsRecursive(refId, defs, destination, visiting);
                }
            }

            visiting.Remove(id);
        }

        private async Task RunBackgroundRefreshLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

                while (!cancellationToken.IsCancellationRequested)
                {
                    await RefreshDueListsAsync(cancellationToken).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Expected on shutdown
            }
        }

        private async Task RefreshDueListsAsync(CancellationToken cancellationToken)
        {
            try
            {
                List<Guid> dueIds;
                await using (var scope = _serviceProvider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    var lists = await db.DomainLists
                        .AsNoTracking()
                        .Where(l => l.Enabled && l.AutoRefreshEnabled)
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false);

                    var now = DateTime.UtcNow;
                    dueIds = [];
                    foreach (var list in lists)
                    {
                        var urls = DeserializeStringList(list.UrlsJson);
                        if (urls.Count == 0)
                        {
                            continue;
                        }

                        var interval = TimeSpan.FromHours(Math.Clamp(list.RefreshIntervalHours, 1, 24));
                        if (!list.LastRefreshedAtUtc.HasValue || now - list.LastRefreshedAtUtc.Value >= interval)
                        {
                            dueIds.Add(list.Id);
                        }
                    }
                }

                foreach (var dueId in dueIds)
                {
                    await ReloadFromDbAsync(fetchExternalUrls: true, onlyRefreshListId: dueId, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background refresh of virtual domain lists failed.");
            }
        }

        private async Task<string> FetchListContentAsync(string url, CancellationToken cancellationToken)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                return await File.ReadAllTextAsync(uri.LocalPath, cancellationToken).ConfigureAwait(false);
            }

            if (File.Exists(url))
            {
                return await File.ReadAllTextAsync(url, cancellationToken).ConfigureAwait(false);
            }

            var client = _httpClientFactory?.CreateClient(nameof(DomainListStore)) ?? SharedFallbackHttpClient;
            using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }

        private string GetCacheFilePath(string url)
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
            return Path.Combine(_cacheDirectory, $"{hash}.txt");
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

        internal static IReadOnlyList<Guid> DeserializeGuidList(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<Guid>>(json, JsonOptions) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }

        private sealed record ParsedListDefinition(
            DomainList Entity,
            List<DomainPattern> OwnPatterns,
            IReadOnlyList<Guid> ReferencedListIds,
            DateTime? LastRefreshedAtUtc,
            string? LastError);

        public sealed record DomainListExportedRules(
            Guid Id,
            string Name,
            IReadOnlyList<string> ExactDomains,
            IReadOnlyList<string> SuffixDomains,
            IReadOnlyList<string> ExceptionExactDomains,
            IReadOnlyList<string> ExceptionSuffixDomains);

        private sealed record CompiledDomainList(
            Guid Id,
            string Name,
            FlatDomainTrie Trie,
            DomainListExportedRules ExportedRules,
            int DomainCount,
            DateTime? LastRefreshedAtUtc,
            string? LastError);

        private sealed record CompiledCatalog(
            FrozenDictionary<Guid, CompiledDomainList> ById,
            FrozenDictionary<string, CompiledDomainList> ByName,
            IReadOnlyList<string> OrderedNames)
        {
            public static CompiledCatalog Empty { get; } = new(
                FrozenDictionary<Guid, CompiledDomainList>.Empty,
                FrozenDictionary<string, CompiledDomainList>.Empty,
                []);
        }
    }
}
