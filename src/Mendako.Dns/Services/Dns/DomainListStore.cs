using System.Collections.Frozen;
using System.Runtime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mendako.Dns.Filtering;
using Mendako.Models;
using Mendako.Scripts.Interfaces;
using Mendako.Utils;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Services
{
    public sealed class DomainListStore : IHostedService, IListManager, IDisposable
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
        private CancellationTokenSource? _debouncedReloadCts;
        private readonly Lock _debounceLock = new();

        public event Action? ListsChanged;

        IReadOnlyList<string> IListManager.GetListNames() => Volatile.Read(ref _catalog).OrderedNames;

        IMendakoList? IListManager.GetList(string nameOrId)
        {
            var compiled = ResolveCompiledList(nameOrId);
            return compiled is null ? null : new ManagedDomainListHandle(this, compiled);
        }

        private CompiledDomainList? ResolveCompiledList(string? listNameOrId)
        {
            if (string.IsNullOrWhiteSpace(listNameOrId))
            {
                return null;
            }

            var catalog = Volatile.Read(ref _catalog);
            var trimmed = listNameOrId.Trim();
            if (Guid.TryParse(trimmed, out var id) && catalog.ById.TryGetValue(id, out var byId))
            {
                return byId;
            }

            return catalog.ByName.TryGetValue(trimmed, out var byName) ? byName : null;
        }

        private void ScheduleDebouncedReload()
        {
            CancellationTokenSource cts;
            lock (_debounceLock)
            {
                if (_debouncedReloadCts is not null)
                {
                    try { _debouncedReloadCts.Cancel(); } catch (ObjectDisposedException) { }
                    _debouncedReloadCts.Dispose();
                }

                cts = new CancellationTokenSource();
                _debouncedReloadCts = cts;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(1200), cts.Token).ConfigureAwait(false);
                    await ReloadFromDbAsync(fetchExternalUrls: false, onlyRefreshListId: null, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Coalesced by a newer edit or shutdown
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Debounced DomainListStore reload failed.");
                }
            });
        }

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
            var exact = new HashSet<string>(StringComparer.Ordinal);
            var suffixes = new HashSet<string>(StringComparer.Ordinal);
            var excExact = new HashSet<string>(StringComparer.Ordinal);
            var excSuffixes = new HashSet<string>(StringComparer.Ordinal);

            foreach (var p in patterns)
            {
                // Patterns emitted by DomainListParser are already trimmed, dot-stripped, and lowercase.
                var d = p.Domain;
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

                var entityLookupByName = entities
                    .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

                foreach (var entity in entities)
                {
                    var urls = DeserializeStringList(entity.UrlsJson);
                    var domains = DeserializeStringList(entity.DomainsJson);
                    var excludeEntries = DeserializeStringList(entity.ExcludeDomainsJson);
                    var referencedIds = DeserializeGuidList(entity.ReferencedListIdsJson);

                    var excludeDomainLines = new List<string>();
                    var excludeUrls = new List<string>();
                    var excludedReferencedIds = new List<Guid>();

                    foreach (var rawExc in excludeEntries)
                    {
                        var exc = rawExc?.Trim() ?? string.Empty;
                        if (string.IsNullOrEmpty(exc))
                        {
                            continue;
                        }

                        if (IsListUrl(exc))
                        {
                            excludeUrls.Add(exc);
                        }
                        else if (exc.StartsWith('@'))
                        {
                            var refSpec = exc.StartsWith("@list:", StringComparison.OrdinalIgnoreCase)
                                ? exc[6..].Trim()
                                : exc[1..].Trim();
                            if (Guid.TryParse(refSpec, out var refGuid) && refGuid != Guid.Empty && refGuid != entity.Id)
                            {
                                excludedReferencedIds.Add(refGuid);
                            }
                            else if (entityLookupByName.TryGetValue(refSpec, out var matchedId) && matchedId != entity.Id)
                            {
                                excludedReferencedIds.Add(matchedId);
                            }
                        }
                        else
                        {
                            excludeDomainLines.Add(exc);
                        }
                    }

                    var ownPatterns = new List<DomainPattern>();
                    ownPatterns.AddRange(DomainListParser.ParseLines(domains, entity.MatchSubdomains, includeExceptions: true));
                    ownPatterns.AddRange(DomainListParser.ParseLines(excludeDomainLines, entity.MatchSubdomains, includeExceptions: true, forceAsException: true));

                    var hasAnyUrls = urls.Count > 0 || excludeUrls.Count > 0;
                    var shouldFetchThis = fetchExternalUrls
                        && entity.Enabled
                        && hasAnyUrls
                        && (!onlyRefreshListId.HasValue || onlyRefreshListId.Value == entity.Id);

                    var listError = entity.LastError;
                    var listRefreshedAt = entity.LastRefreshedAtUtc;

                    if (entity.Enabled && hasAnyUrls)
                    {
                        var errors = new List<string>();
                        var fetchedAny = false;

                        var urlItems = urls.Select(u => (Url: u, IsExcluded: false))
                            .Concat(excludeUrls.Select(u => (Url: u, IsExcluded: true)))
                            .ToList();

                        using var throttle = new SemaphoreSlim(6, 6);
                        var urlTasks = urlItems.Select(async item =>
                        {
                            await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
                            try
                            {
                                var cachePath = GetCacheFilePath(item.Url);
                                List<DomainPattern>? parsed = null;
                                string? error = null;
                                var fetched = false;

                                if (shouldFetchThis)
                                {
                                    try
                                    {
                                        var content = await FetchListContentAsync(item.Url, cancellationToken).ConfigureAwait(false);
                                        var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
                                        await File.WriteAllTextAsync(tempPath, content, cancellationToken).ConfigureAwait(false);
                                        File.Move(tempPath, cachePath, overwrite: true);
                                        fetched = true;

                                        using var reader = new StringReader(content);
                                        parsed = DomainListParser.ParseReader(reader, entity.MatchSubdomains, includeExceptions: true);
                                    }
                                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                                    {
                                        throw;
                                    }
                                    catch (Exception ex)
                                    {
                                        _logger.LogWarning(ex, "Failed to download domain list '{Url}' for virtual list '{ListName}'.", item.Url, entity.Name);
                                        error = $"{item.Url}: {ex.Message}";
                                    }
                                }

                                if (parsed is null && File.Exists(cachePath))
                                {
                                    using var reader = File.OpenText(cachePath);
                                    parsed = DomainListParser.ParseReader(reader, entity.MatchSubdomains, includeExceptions: true);
                                }

                                if (parsed is not null && item.IsExcluded)
                                {
                                    parsed = parsed.Select(p => p with { IsException = true }).ToList();
                                }

                                return (Parsed: parsed, Error: error, Fetched: fetched);
                            }
                            finally
                            {
                                throttle.Release();
                            }
                        });

                        var results = await Task.WhenAll(urlTasks).ConfigureAwait(false);
                        foreach (var result in results)
                        {
                            if (result.Fetched)
                            {
                                fetchedAny = true;
                            }

                            if (result.Error is not null)
                            {
                                errors.Add(result.Error);
                            }

                            if (result.Parsed is not null)
                            {
                                ownPatterns.AddRange(result.Parsed);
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
                        excludedReferencedIds.Distinct().ToList(),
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
            HashSet<Guid> visiting,
            bool forceException = false)
        {
            if (!visiting.Add(id))
            {
                return;
            }

            if (defs.TryGetValue(id, out var def) && def.Entity.Enabled)
            {
                if (forceException)
                {
                    foreach (var p in def.OwnPatterns)
                    {
                        destination.Add(p with { IsException = true });
                    }
                }
                else
                {
                    destination.AddRange(def.OwnPatterns);
                }

                foreach (var refId in def.ReferencedListIds)
                {
                    CollectPatternsRecursive(refId, defs, destination, visiting, forceException);
                }

                foreach (var excludedRefId in def.ExcludedReferencedListIds)
                {
                    CollectPatternsRecursive(excludedRefId, defs, destination, visiting, forceException: true);
                }
            }

            visiting.Remove(id);
        }

        private static bool IsListUrl(string value)
        {
            return value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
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
            IReadOnlyList<Guid> ExcludedReferencedListIds,
            DateTime? LastRefreshedAtUtc,
            string? LastError);

        private sealed class ManagedDomainListHandle(DomainListStore store, CompiledDomainList compiled) : IMendakoList
        {
            public Guid Id => compiled.Id;

            public string Name => compiled.Name;

            public int DomainCount => store.ResolveCompiledList(compiled.Id.ToString())?.DomainCount ?? compiled.DomainCount;

            public IReadOnlyList<string> GetEntries()
            {
                using var scope = store._serviceProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var entity = db.DomainLists.AsNoTracking().FirstOrDefault(l => l.Id == compiled.Id);
                if (entity is null)
                {
                    return [];
                }

                if (!string.IsNullOrWhiteSpace(entity.RawContent))
                {
                    return entity.RawContent
                        .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(l => !l.StartsWith('#') && !l.StartsWith("//", StringComparison.Ordinal))
                        .ToArray();
                }

                var entries = new List<string>();
                entries.AddRange(DeserializeStringList(entity.UrlsJson));
                entries.AddRange(DeserializeStringList(entity.DomainsJson));
                entries.AddRange(DeserializeStringList(entity.ExcludeDomainsJson).Select(e => $"!{e}"));
                return entries;
            }

            public async ValueTask<bool> AddAsync(string entry, CancellationToken cancellationToken = default)
            {
                var line = entry?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(line))
                {
                    return false;
                }

                await store._reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await using var scope = store._serviceProvider.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    var entity = await db.DomainLists.FirstOrDefaultAsync(l => l.Id == compiled.Id, cancellationToken).ConfigureAwait(false);
                    if (entity is null)
                    {
                        return false;
                    }

                    var isException = line.StartsWith('!');
                    var payload = isException ? line[1..].Trim() : line;
                    if (string.IsNullOrEmpty(payload))
                    {
                        return false;
                    }

                    var targetChanged = false;
                    if (isException)
                    {
                        var excludes = DeserializeStringList(entity.ExcludeDomainsJson).ToList();
                        if (!excludes.Contains(payload, StringComparer.OrdinalIgnoreCase))
                        {
                            excludes.Add(payload);
                            entity.ExcludeDomainsJson = JsonSerializer.Serialize(excludes, JsonOptions);
                            targetChanged = true;
                        }
                    }
                    else if (IsListUrl(payload))
                    {
                        var urls = DeserializeStringList(entity.UrlsJson).ToList();
                        if (!urls.Contains(payload, StringComparer.OrdinalIgnoreCase))
                        {
                            urls.Add(payload);
                            entity.UrlsJson = JsonSerializer.Serialize(urls, JsonOptions);
                            targetChanged = true;
                        }
                    }
                    else if (payload.StartsWith('@'))
                    {
                        var refSpec = payload.StartsWith("@list:", StringComparison.OrdinalIgnoreCase)
                            ? payload[6..].Trim()
                            : payload[1..].Trim();
                        var targetList = Guid.TryParse(refSpec, out var parsedId)
                            ? await db.DomainLists.AsNoTracking().FirstOrDefaultAsync(l => l.Id == parsedId, cancellationToken).ConfigureAwait(false)
                            : await db.DomainLists.AsNoTracking().FirstOrDefaultAsync(l => l.Name.ToLower() == refSpec.ToLower(), cancellationToken).ConfigureAwait(false);
                        if (targetList is null || targetList.Id == entity.Id)
                        {
                            return false;
                        }

                        var refs = DeserializeGuidList(entity.ReferencedListIdsJson).ToList();
                        if (!refs.Contains(targetList.Id))
                        {
                            refs.Add(targetList.Id);
                            entity.ReferencedListIdsJson = JsonSerializer.Serialize(refs, JsonOptions);
                            targetChanged = true;
                        }
                    }
                    else
                    {
                        var domains = DeserializeStringList(entity.DomainsJson).ToList();
                        if (!domains.Contains(payload, StringComparer.OrdinalIgnoreCase))
                        {
                            domains.Add(payload);
                            entity.DomainsJson = JsonSerializer.Serialize(domains, JsonOptions);
                            targetChanged = true;
                        }
                    }

                    if (!targetChanged)
                    {
                        return false;
                    }

                    entity.RawContent = string.IsNullOrWhiteSpace(entity.RawContent)
                        ? line
                        : $"{entity.RawContent.TrimEnd()}\n{line}";
                    entity.UpdatedAtUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    store._reloadLock.Release();
                }

                store.ScheduleDebouncedReload();
                return true;
            }

            public async ValueTask<bool> RemoveAsync(string entry, CancellationToken cancellationToken = default)
            {
                var line = entry?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(line))
                {
                    return false;
                }

                await store._reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await using var scope = store._serviceProvider.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    var entity = await db.DomainLists.FirstOrDefaultAsync(l => l.Id == compiled.Id, cancellationToken).ConfigureAwait(false);
                    if (entity is null)
                    {
                        return false;
                    }

                    var isException = line.StartsWith('!');
                    var payload = isException ? line[1..].Trim() : line;
                    var changed = false;

                    if (isException)
                    {
                        var excludes = DeserializeStringList(entity.ExcludeDomainsJson).ToList();
                        if (excludes.RemoveAll(x => string.Equals(x, payload, StringComparison.OrdinalIgnoreCase)) > 0)
                        {
                            entity.ExcludeDomainsJson = JsonSerializer.Serialize(excludes, JsonOptions);
                            changed = true;
                        }
                    }
                    else if (IsListUrl(payload))
                    {
                        var urls = DeserializeStringList(entity.UrlsJson).ToList();
                        if (urls.RemoveAll(x => string.Equals(x, payload, StringComparison.OrdinalIgnoreCase)) > 0)
                        {
                            entity.UrlsJson = JsonSerializer.Serialize(urls, JsonOptions);
                            changed = true;
                        }
                    }
                    else if (payload.StartsWith('@'))
                    {
                        var refSpec = payload.StartsWith("@list:", StringComparison.OrdinalIgnoreCase)
                            ? payload[6..].Trim()
                            : payload[1..].Trim();
                        var targetList = Guid.TryParse(refSpec, out var parsedId)
                            ? await db.DomainLists.AsNoTracking().FirstOrDefaultAsync(l => l.Id == parsedId, cancellationToken).ConfigureAwait(false)
                            : await db.DomainLists.AsNoTracking().FirstOrDefaultAsync(l => l.Name.ToLower() == refSpec.ToLower(), cancellationToken).ConfigureAwait(false);
                        if (targetList is not null)
                        {
                            var refs = DeserializeGuidList(entity.ReferencedListIdsJson).ToList();
                            if (refs.Remove(targetList.Id))
                            {
                                entity.ReferencedListIdsJson = JsonSerializer.Serialize(refs, JsonOptions);
                                changed = true;
                            }
                        }
                    }
                    else
                    {
                        var domains = DeserializeStringList(entity.DomainsJson).ToList();
                        if (domains.RemoveAll(x => string.Equals(x, payload, StringComparison.OrdinalIgnoreCase)) > 0)
                        {
                            entity.DomainsJson = JsonSerializer.Serialize(domains, JsonOptions);
                            changed = true;
                        }
                    }

                    if (!changed)
                    {
                        return false;
                    }

                    if (!string.IsNullOrWhiteSpace(entity.RawContent))
                    {
                        var kept = entity.RawContent
                            .Split(["\r\n", "\n"], StringSplitOptions.None)
                            .Where(l => !string.Equals(l.Trim(), line, StringComparison.OrdinalIgnoreCase));
                        entity.RawContent = string.Join('\n', kept);
                    }

                    entity.UpdatedAtUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    store._reloadLock.Release();
                }

                store.ScheduleDebouncedReload();
                return true;
            }

            public async ValueTask<int> ReplaceAllAsync(IEnumerable<string> entries, CancellationToken cancellationToken = default)
            {
                ArgumentNullException.ThrowIfNull(entries);

                var cleaned = entries
                    .Where(e => !string.IsNullOrWhiteSpace(e))
                    .Select(e => e.Trim())
                    .ToList();

                var urls = new List<string>();
                var domains = new List<string>();
                var excludes = new List<string>();
                var refNames = new List<string>();

                foreach (var raw in cleaned)
                {
                    var line = raw;
                    var hashIdx = line.IndexOf('#');
                    if (hashIdx >= 0)
                    {
                        line = line[..hashIdx].Trim();
                    }

                    if (line.Length == 0)
                    {
                        continue;
                    }

                    if (line.StartsWith('!'))
                    {
                        var target = line[1..].Trim();
                        if (target.Length > 0 && !target.StartsWith('@') && !target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            excludes.Add(target);
                        }
                    }
                    else if (line.StartsWith('@'))
                    {
                        var refName = line[1..].Trim();
                        if (refName.StartsWith("list:", StringComparison.OrdinalIgnoreCase))
                        {
                            refName = refName[5..].Trim();
                        }

                        if (refName.Length > 0)
                        {
                            refNames.Add(refName);
                        }
                    }
                    else if (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        urls.Add(line);
                    }
                    else
                    {
                        domains.Add(line);
                    }
                }

                var fetchExternal = false;
                await store._reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await using var scope = store._serviceProvider.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    var entity = await db.DomainLists.FirstOrDefaultAsync(l => l.Id == compiled.Id, cancellationToken).ConfigureAwait(false);
                    if (entity is null)
                    {
                        return 0;
                    }

                    var allLists = await db.DomainLists
                        .AsNoTracking()
                        .Select(l => new { l.Id, l.Name })
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false);
                    var nameToId = allLists.ToDictionary(l => l.Name, l => l.Id, StringComparer.OrdinalIgnoreCase);

                    var refIds = refNames
                        .Select(n => nameToId.TryGetValue(n, out var id) ? id : Guid.Empty)
                        .Where(id => id != Guid.Empty && id != entity.Id)
                        .Distinct()
                        .ToList();

                    var distinctUrls = urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var oldUrls = DeserializeStringList(entity.UrlsJson);
                    fetchExternal = !oldUrls.SequenceEqual(distinctUrls, StringComparer.OrdinalIgnoreCase);

                    entity.UrlsJson = JsonSerializer.Serialize(distinctUrls, JsonOptions);
                    entity.DomainsJson = JsonSerializer.Serialize(domains.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), JsonOptions);
                    entity.ExcludeDomainsJson = JsonSerializer.Serialize(excludes.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), JsonOptions);
                    entity.ReferencedListIdsJson = JsonSerializer.Serialize(refIds, JsonOptions);
                    entity.RawContent = string.Join('\n', cleaned);
                    entity.UpdatedAtUtc = DateTime.UtcNow;

                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    store._reloadLock.Release();
                }

                await store.ReloadFromDbAsync(fetchExternalUrls: fetchExternal, onlyRefreshListId: compiled.Id, cancellationToken).ConfigureAwait(false);
                return cleaned.Count;
            }
        }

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
