using System.Collections.Concurrent;
using System.Net;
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
    public sealed class IpListStore : IHostedService, IIpListManager, IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private static readonly HttpClient SharedFallbackHttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(30),
        };

        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<IpListStore> _logger;
        private readonly IHttpClientFactory? _httpClientFactory;
        private readonly string _cacheDirectory;
        private readonly SemaphoreSlim _reloadLock = new(1, 1);
        private readonly Lock _debounceLock = new();

        private CompiledCatalog _catalog = CompiledCatalog.Empty;
        private CancellationTokenSource? _backgroundCts;
        private Task? _backgroundTask;
        private CancellationTokenSource? _debouncedReloadCts;

        public event Action? ListsChanged;

        [ActivatorUtilitiesConstructor]
        public IpListStore(
            IServiceProvider serviceProvider,
            ILogger<IpListStore> logger,
            IHttpClientFactory? httpClientFactory = null)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
            _httpClientFactory = httpClientFactory;
            _cacheDirectory = Path.Combine(AppPaths.DataDirectory, "ip-lists");
        }

        IReadOnlyList<string> IIpListManager.GetListNames() => Volatile.Read(ref _catalog).OrderedNames;

        IMendakoIpList? IIpListManager.GetList(string nameOrId)
        {
            var compiled = ResolveCompiledList(nameOrId);
            return compiled is null ? null : new ManagedIpListHandle(this, compiled);
        }

        public bool IsMatch(string? nameOrId, IPAddress address)
        {
            var compiled = ResolveCompiledList(nameOrId);
            return compiled is not null && compiled.Enabled && compiled.Ranges.Contains(address);
        }

        public bool IsMatch(string? nameOrId, string ip)
        {
            return IPAddress.TryParse(ip.Trim(), out var parsed) && IsMatch(nameOrId, parsed);
        }

        public IReadOnlyList<string> GetAllListNames() => Volatile.Read(ref _catalog).OrderedNames;

        public bool TryGetRuntimeStats(Guid listId, out int rangeCount)
        {
            var catalog = Volatile.Read(ref _catalog);
            if (catalog.ById.TryGetValue(listId, out var compiled))
            {
                rangeCount = compiled.Ranges.TotalRangeCount;
                return true;
            }

            rangeCount = 0;
            return false;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(_cacheDirectory);
            _backgroundCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _backgroundTask = RunRefreshLoopAsync(_backgroundCts.Token);
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (_backgroundCts is not null)
            {
                await _backgroundCts.CancelAsync().ConfigureAwait(false);
            }

            if (_backgroundTask is not null)
            {
                try
                {
                    await _backgroundTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected on shutdown
                }
            }
        }

        public void Dispose()
        {
            _backgroundCts?.Dispose();
            lock (_debounceLock)
            {
                _debouncedReloadCts?.Cancel();
                _debouncedReloadCts?.Dispose();
                _debouncedReloadCts = null;
            }

            _reloadLock.Dispose();
        }

        public Task ReloadFromDbAsync(
            bool fetchExternalUrls = false,
            Guid? onlyRefreshListId = null,
            CancellationToken cancellationToken = default)
        {
            IReadOnlySet<Guid>? filter = onlyRefreshListId.HasValue
                ? new HashSet<Guid> { onlyRefreshListId.Value }
                : null;
            return ReloadFromDbAsync(fetchExternalUrls, filter, cancellationToken);
        }

        public async Task ReloadFromDbAsync(
            bool fetchExternalUrls,
            IReadOnlySet<Guid>? onlyRefreshListIds,
            CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(_cacheDirectory);

            // Download all due/missing URLs across all target IP lists in parallel before taking _reloadLock.
            var fetchErrors = new ConcurrentDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> urlsToFetch;
            await using (var preScope = _serviceProvider.CreateAsyncScope())
            {
                var preDb = preScope.ServiceProvider.GetRequiredService<AppContext>();
                var preLists = await preDb.IpLists
                    .AsNoTracking()
                    .Select(l => new { l.Id, l.UrlsJson, l.RawContent })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                urlsToFetch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var list in preLists)
                {
                    var targeted = fetchExternalUrls
                        && (onlyRefreshListIds is null || onlyRefreshListIds.Contains(list.Id));

                    foreach (var url in DeserializeStringList(list.UrlsJson).Concat(ExtractExcludeUrls(list.RawContent)))
                    {
                        var trimmed = url?.Trim();
                        if (string.IsNullOrEmpty(trimmed))
                        {
                            continue;
                        }

                        if (targeted || !File.Exists(GetCacheFilePath(trimmed)))
                        {
                            urlsToFetch.Add(trimmed);
                        }
                    }
                }
            }

            if (urlsToFetch.Count > 0)
            {
                var parallelism = Math.Clamp(urlsToFetch.Count, 1, 12);
                await Parallel.ForEachAsync(
                    urlsToFetch,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = parallelism,
                        CancellationToken = cancellationToken,
                    },
                    async (url, ct) =>
                    {
                        var err = await FetchUrlToCacheAsync(url, GetCacheFilePath(url), ct).ConfigureAwait(false);
                        fetchErrors[url] = err;
                    }).ConfigureAwait(false);
            }

            await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var scope = _serviceProvider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();

                var lists = await db.IpLists
                    .OrderBy(l => l.Name)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var idToList = lists.ToDictionary(l => l.Id);
                var nameToList = new Dictionary<string, IpList>(StringComparer.OrdinalIgnoreCase);
                foreach (var list in lists)
                {
                    nameToList[list.Name] = list;
                }

                var urlLinesCache = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var errorsByList = new Dictionary<Guid, string?>();
                var dbChanged = false;

                foreach (var list in lists)
                {
                    var shouldUpdateStats = fetchExternalUrls
                        && (onlyRefreshListIds is null || onlyRefreshListIds.Contains(list.Id));

                    var urls = DeserializeStringList(list.UrlsJson);
                    var excludeUrls = ExtractExcludeUrls(list.RawContent);
                    var allUrls = urls.Concat(excludeUrls)
                        .Select(u => u?.Trim() ?? string.Empty)
                        .Where(u => !string.IsNullOrEmpty(u))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    string? firstError = null;
                    foreach (var url in allUrls)
                    {
                        if (fetchErrors.TryGetValue(url, out var fetchErr) && fetchErr is not null && firstError is null)
                        {
                            firstError = fetchErr;
                        }

                        if (!urlLinesCache.ContainsKey(url))
                        {
                            urlLinesCache[url] = await ReadCachedUrlEntriesAsync(GetCacheFilePath(url), cancellationToken).ConfigureAwait(false);
                        }
                    }

                    errorsByList[list.Id] = firstError;

                    if (shouldUpdateStats)
                    {
                        list.LastRefreshedAtUtc = DateTime.UtcNow;
                        list.LastError = firstError;
                        dbChanged = true;
                    }
                }

                var compiledById = new Dictionary<Guid, CompiledIpList>(lists.Count);
                var compiledByName = new Dictionary<string, CompiledIpList>(lists.Count, StringComparer.OrdinalIgnoreCase);
                var orderedNames = new List<string>(lists.Count);

                var rawSets = new Dictionary<Guid, IpRangeSet>(lists.Count);
                var building = new HashSet<Guid>();

                IpRangeSet BuildRecursive(IpList list)
                {
                    if (rawSets.TryGetValue(list.Id, out var cached))
                    {
                        return cached;
                    }

                    if (!building.Add(list.Id))
                    {
                        return IpRangeSet.Empty;
                    }

                    try
                    {
                        var builder = new IpRangeSetBuilder();

                        foreach (var entry in DeserializeStringList(list.EntriesJson))
                        {
                            builder.AddInclude(entry);
                        }

                        foreach (var url in DeserializeStringList(list.UrlsJson))
                        {
                            if (urlLinesCache.TryGetValue(url, out var urlEntries))
                            {
                                foreach (var item in urlEntries)
                                {
                                    builder.AddInclude(item);
                                }
                            }
                        }

                        foreach (var refId in DeserializeGuidList(list.ReferencedListIdsJson))
                        {
                            if (idToList.TryGetValue(refId, out var refList))
                            {
                                builder.MergeFrom(BuildRecursive(refList), exclude: false);
                            }
                        }

                        foreach (var exc in DeserializeStringList(list.ExcludeEntriesJson))
                        {
                            builder.AddExclude(exc);
                        }

                        // Support !@list:Name and !https://... directly from RawContent
                        foreach (var rawLine in SplitRawLines(list.RawContent))
                        {
                            var line = StripComment(rawLine).Trim();
                            if (!line.StartsWith('!'))
                            {
                                continue;
                            }

                            var target = line[1..].Trim();
                            if (target.StartsWith('@'))
                            {
                                var refName = target[1..].Trim();
                                if (refName.StartsWith("list:", StringComparison.OrdinalIgnoreCase))
                                {
                                    refName = refName[5..].Trim();
                                }

                                if (nameToList.TryGetValue(refName, out var excList))
                                {
                                    builder.MergeFrom(BuildRecursive(excList), exclude: true);
                                }
                            }
                            else if (IsHttpUrl(target) && urlLinesCache.TryGetValue(target, out var excUrlEntries))
                            {
                                foreach (var item in excUrlEntries)
                                {
                                    builder.AddExclude(item);
                                }
                            }
                        }

                        var built = builder.Build();
                        rawSets[list.Id] = built;
                        return built;
                    }
                    finally
                    {
                        building.Remove(list.Id);
                    }
                }

                foreach (var list in lists)
                {
                    var ranges = BuildRecursive(list);
                    var entryCount = CountEntries(list, urlLinesCache);

                    if (list.LastEntryCount != entryCount)
                    {
                        list.LastEntryCount = entryCount;
                        dbChanged = true;
                    }

                    var compiled = new CompiledIpList(list.Id, list.Name, list.Enabled, ranges, entryCount);
                    compiledById[list.Id] = compiled;
                    compiledByName[list.Name] = compiled;
                    orderedNames.Add(list.Name);
                }

                if (dbChanged)
                {
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                Interlocked.Exchange(ref _catalog, new CompiledCatalog(compiledById, compiledByName, orderedNames));
                ListsChanged?.Invoke();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to reload IP lists from database.");
            }
            finally
            {
                _reloadLock.Release();
            }
        }

        private async Task RunRefreshLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(15), cancellationToken).ConfigureAwait(false);

                    await using var scope = _serviceProvider.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    var lists = await db.IpLists
                        .AsNoTracking()
                        .Where(l => l.Enabled && l.AutoRefreshEnabled)
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false);

                    var now = DateTime.UtcNow;
                    var dueIds = new HashSet<Guid>();
                    foreach (var list in lists)
                    {
                        var urls = DeserializeStringList(list.UrlsJson);
                        if (urls.Count == 0 && ExtractExcludeUrls(list.RawContent).Count == 0)
                        {
                            continue;
                        }

                        var interval = TimeSpan.FromHours(Math.Clamp(list.RefreshIntervalHours, 1, 24));
                        if (!list.LastRefreshedAtUtc.HasValue || now - list.LastRefreshedAtUtc.Value >= interval)
                        {
                            dueIds.Add(list.Id);
                        }
                    }

                    if (dueIds.Count > 0)
                    {
                        await ReloadFromDbAsync(fetchExternalUrls: true, onlyRefreshListIds: dueIds, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Periodic IP list refresh failed.");
                }
            }
        }

        private async Task<string?> FetchUrlToCacheAsync(
            string url,
            string cachePath,
            CancellationToken cancellationToken)
        {
            var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                var client = _httpClientFactory?.CreateClient(nameof(IpListStore)) ?? SharedFallbackHttpClient;
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var src = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    await src.CopyToAsync(dst, 65536, cancellationToken).ConfigureAwait(false);
                }

                File.Move(tempPath, cachePath, overwrite: true);
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Best-effort temp cleanup
                }

                _logger.LogWarning(ex, "Failed to download IP list URL {Url}", url);
                return $"Failed to fetch '{url}': {ex.Message}";
            }
        }

        private static async Task<List<string>> ReadCachedUrlEntriesAsync(
            string cachePath,
            CancellationToken cancellationToken)
        {
            if (!File.Exists(cachePath))
            {
                return [];
            }

            var parsed = new List<string>();
            using var reader = File.OpenText(cachePath);
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } rawLine)
            {
                var line = StripComment(rawLine).Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                // Some external IP feeds append metadata after comma/space/semicolon.
                var token = line;
                var sep = token.IndexOfAny([',', ';', ' ', '\t']);
                if (sep > 0)
                {
                    token = token[..sep].Trim();
                }

                if (IpRangeSet.IsValidEntry(token))
                {
                    parsed.Add(token);
                }
            }

            return parsed;
        }

        private string GetCacheFilePath(string url)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url.Trim())));
            return Path.Combine(_cacheDirectory, $"{hash}.txt");
        }

        private CompiledIpList? ResolveCompiledList(string? listNameOrId)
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
                    _logger.LogWarning(ex, "Debounced IpListStore reload failed.");
                }
            });
        }

        private async Task<bool> MutateEntryAsync(Guid listId, string entry, bool add, CancellationToken cancellationToken)
        {
            var trimmed = entry.Trim();
            if (trimmed.Length == 0)
            {
                return false;
            }

            await using var scope = _serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppContext>();
            var entity = await db.IpLists.FirstOrDefaultAsync(l => l.Id == listId, cancellationToken).ConfigureAwait(false);
            if (entity is null)
            {
                return false;
            }

            var isExclude = trimmed.StartsWith('!');
            var payload = isExclude ? trimmed[1..].Trim() : trimmed;
            if (!IpRangeSet.IsValidEntry(payload))
            {
                return false;
            }

            var targetJson = isExclude ? entity.ExcludeEntriesJson : entity.EntriesJson;
            var entries = DeserializeStringList(targetJson);

            bool changed;
            if (add)
            {
                if (entries.Contains(payload, StringComparer.OrdinalIgnoreCase))
                {
                    return false;
                }

                entries.Add(payload);
                changed = true;
            }
            else
            {
                changed = entries.RemoveAll(e => string.Equals(e, payload, StringComparison.OrdinalIgnoreCase)) > 0;
            }

            if (!changed)
            {
                return false;
            }

            if (isExclude)
            {
                entity.ExcludeEntriesJson = JsonSerializer.Serialize(entries, JsonOptions);
            }
            else
            {
                entity.EntriesJson = JsonSerializer.Serialize(entries, JsonOptions);
            }

            var lines = SplitRawLines(entity.RawContent).ToList();
            if (add)
            {
                lines.Add(trimmed);
            }
            else
            {
                lines.RemoveAll(l => string.Equals(StripComment(l).Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
            }

            entity.RawContent = string.Join('\n', lines);
            entity.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            ScheduleDebouncedReload();
            return true;
        }

        private async Task<int> ReplaceAllEntriesAsync(Guid listId, IEnumerable<string> rawEntries, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(rawEntries);

            var cleaned = rawEntries
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(e => e.Trim())
                .ToList();

            var urls = new List<string>();
            var entries = new List<string>();
            var excludes = new List<string>();
            var refNames = new List<string>();

            foreach (var raw in cleaned)
            {
                var line = StripComment(raw).Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (line.StartsWith('!'))
                {
                    var target = line[1..].Trim();
                    if (!target.StartsWith('@') && !IsHttpUrl(target) && IpRangeSet.IsValidEntry(target))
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
                else if (IsHttpUrl(line))
                {
                    urls.Add(line);
                }
                else if (IpRangeSet.IsValidEntry(line))
                {
                    entries.Add(line);
                }
            }

            bool fetchExternal;
            await using (var scope = _serviceProvider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var entity = await db.IpLists.FirstOrDefaultAsync(l => l.Id == listId, cancellationToken).ConfigureAwait(false);
                if (entity is null)
                {
                    return 0;
                }

                var allLists = await db.IpLists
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
                entity.EntriesJson = JsonSerializer.Serialize(entries.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), JsonOptions);
                entity.ExcludeEntriesJson = JsonSerializer.Serialize(excludes.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), JsonOptions);
                entity.ReferencedListIdsJson = JsonSerializer.Serialize(refIds, JsonOptions);
                entity.RawContent = string.Join('\n', cleaned);
                entity.UpdatedAtUtc = DateTime.UtcNow;

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            await ReloadFromDbAsync(fetchExternalUrls: fetchExternal, onlyRefreshListId: listId, cancellationToken).ConfigureAwait(false);
            return entries.Count + urls.Count + excludes.Count;
        }

        private async Task<IReadOnlyList<string>> ReadRawEntriesAsync(Guid listId)
        {
            await using var scope = _serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppContext>();
            var entity = await db.IpLists.AsNoTracking().FirstOrDefaultAsync(l => l.Id == listId).ConfigureAwait(false);
            if (entity is null)
            {
                return [];
            }

            var items = new List<string>();
            items.AddRange(DeserializeStringList(entity.UrlsJson));
            items.AddRange(DeserializeStringList(entity.EntriesJson));
            foreach (var exc in DeserializeStringList(entity.ExcludeEntriesJson))
            {
                items.Add($"!{exc}");
            }

            return items;
        }

        private static int CountEntries(IpList list, Dictionary<string, List<string>> urlLinesCache)
        {
            var count = DeserializeStringList(list.EntriesJson).Count;
            foreach (var url in DeserializeStringList(list.UrlsJson))
            {
                if (urlLinesCache.TryGetValue(url, out var items))
                {
                    count += items.Count;
                }
            }

            return count;
        }

        private static List<string> ExtractExcludeUrls(string rawContent)
        {
            var result = new List<string>();
            foreach (var rawLine in SplitRawLines(rawContent))
            {
                var line = StripComment(rawLine).Trim();
                if (!line.StartsWith('!'))
                {
                    continue;
                }

                var target = line[1..].Trim();
                if (IsHttpUrl(target))
                {
                    result.Add(target);
                }
            }

            return result;
        }

        public static bool IsHttpUrl(string value) =>
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

        public static string StripComment(string line)
        {
            var hashIdx = line.IndexOf('#');
            return hashIdx >= 0 ? line[..hashIdx] : line;
        }

        public static IEnumerable<string> SplitRawLines(string? raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return [];
            }

            return raw.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Split('\n');
        }

        public static List<string> DeserializeStringList(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<string>>(json, JsonOptions) ?? [];
            }
            catch
            {
                return [];
            }
        }

        public static List<Guid> DeserializeGuidList(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<Guid>>(json, JsonOptions) ?? [];
            }
            catch
            {
                return [];
            }
        }

        private sealed record CompiledIpList(
            Guid Id,
            string Name,
            bool Enabled,
            IpRangeSet Ranges,
            int EntryCount);

        private sealed record CompiledCatalog(
            Dictionary<Guid, CompiledIpList> ById,
            Dictionary<string, CompiledIpList> ByName,
            IReadOnlyList<string> OrderedNames)
        {
            public static readonly CompiledCatalog Empty = new(
                [],
                new Dictionary<string, CompiledIpList>(StringComparer.OrdinalIgnoreCase),
                []);
        }

        private sealed class ManagedIpListHandle(IpListStore store, CompiledIpList compiled) : IMendakoIpList
        {
            public Guid Id => compiled.Id;

            public string Name => compiled.Name;

            public int RangeCount => compiled.Ranges.TotalRangeCount;

            public bool Contains(IPAddress address) => compiled.Enabled && compiled.Ranges.Contains(address);

            public bool Contains(string ip) => compiled.Enabled && compiled.Ranges.Contains(ip);

            public IReadOnlyList<string> GetEntries() =>
                store.ReadRawEntriesAsync(compiled.Id).GetAwaiter().GetResult();

            public ValueTask<bool> AddAsync(string entry, CancellationToken cancellationToken = default) =>
                new(store.MutateEntryAsync(compiled.Id, entry, add: true, cancellationToken));

            public ValueTask<bool> RemoveAsync(string entry, CancellationToken cancellationToken = default) =>
                new(store.MutateEntryAsync(compiled.Id, entry, add: false, cancellationToken));

            public ValueTask<int> ReplaceAllAsync(IEnumerable<string> entries, CancellationToken cancellationToken = default) =>
                new(store.ReplaceAllEntriesAsync(compiled.Id, entries, cancellationToken));
        }
    }
}
