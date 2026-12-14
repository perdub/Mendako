using System.Security.Cryptography;
using System.Text;
using Mendako.Dns;
using Mendako.Dns.Filtering;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Mendako.Utils;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Filters queried domains against public blocklists/allowlists compiled into a zero-allocation flat-array trie.
    /// Loads cached lists at startup, immediately checks for list updates, and periodically rebuilds atomically.
    /// </summary>
    public sealed class DnsPublicListFilter : DnsScript, IDomainMatcher
    {
        private static readonly HttpClient SharedFallbackHttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(30),
        };

        private readonly ILogger<DnsPublicListFilter> _logger;
        private readonly IHttpClientFactory? _httpClientFactory;
        private readonly string _cacheDirectory;
        private readonly Lock _lifecycleLock = new();

        private FlatDomainTrie _trie = FlatDomainTrie.Empty;
        private CancellationTokenSource? _refreshCts;

        [ActivatorUtilitiesConstructor]
        public DnsPublicListFilter(
            ILogger<DnsPublicListFilter> logger,
            IHttpClientFactory? httpClientFactory = null)
            : this(logger, httpClientFactory, null)
        {
        }

        public DnsPublicListFilter(
            ILogger<DnsPublicListFilter> logger,
            IHttpClientFactory? httpClientFactory,
            string? cacheDirectory)
        {
            _logger = logger;
            _httpClientFactory = httpClientFactory;
            _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
                ? Path.Combine(AppPaths.DataDirectory, "blocklists")
                : cacheDirectory;
        }

        [Property(Name = "List URLs", Description = "HTTP(S) or file:// URLs of hosts, plain domain, or AdGuard lists.")]
        public string[] Urls { get; set; } = [];

        [Property(Name = "Mode", Description = "Whether matched domains mark FilterVerdict as Blocked or Allowed.")]
        public DomainFilterMode Mode { get; set; } = DomainFilterMode.Block;

        [Property(Name = "Match Subdomains", Description = "Match subdomains of listed domains by default.")]
        public bool MatchSubdomains { get; set; } = true;

        [Property(Name = "Refresh Interval (Hours)", Description = "Background refresh interval in hours (1-24).")]
        public int RefreshIntervalHours { get; set; } = 4;

        [Property(Name = "Auto Refresh", Description = "Check all lists on startup and refresh periodically.")]
        public bool AutoRefreshEnabled { get; set; } = true;

        [Property(Name = "On Match", Description = "Optional branch invoked when a domain matches (e.g., response/block node).")]
        public DnsScript? OnMatch { get; set; }

        public int LoadedDomainCount => Volatile.Read(ref _trie).DomainCount;

        public bool IsMatch(ReadOnlySpan<char> domain)
        {
            return Volatile.Read(ref _trie).IsMatch(domain);
        }

        public override async ValueTask Init()
        {
            StopBackgroundRefresh();

            await LoadFromDiskCacheAsync().ConfigureAwait(false);

            if (AutoRefreshEnabled && Urls.Length > 0)
            {
                var cts = new CancellationTokenSource();
                lock (_lifecycleLock)
                {
                    _refreshCts = cts;
                    _ = RunRefreshLoopAsync(cts.Token);
                }
            }
        }

        public async Task<int> RefreshListsAsync(CancellationToken cancellationToken = default)
        {
            var validUrls = Urls
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Select(u => u.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (validUrls.Length == 0)
            {
                Interlocked.Exchange(ref _trie, FlatDomainTrie.Empty);
                return 0;
            }

            Directory.CreateDirectory(_cacheDirectory);

            var patterns = new List<DomainPattern>();
            foreach (var url in validUrls)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var cachePath = GetCacheFilePath(url);
                try
                {
                    var content = await FetchListContentAsync(url, cancellationToken).ConfigureAwait(false);
                    var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
                    await File.WriteAllTextAsync(tempPath, content, cancellationToken).ConfigureAwait(false);
                    File.Move(tempPath, cachePath, overwrite: true);

                    using var reader = new StringReader(content);
                    patterns.AddRange(DomainListParser.ParseReader(reader, MatchSubdomains));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to download domain list '{Url}'. Falling back to cached copy if present.", url);
                    if (File.Exists(cachePath))
                    {
                        using var reader = File.OpenText(cachePath);
                        patterns.AddRange(DomainListParser.ParseReader(reader, MatchSubdomains));
                    }
                }
            }

            var nextTrie = FlatDomainTrie.Build(patterns);
            Interlocked.Exchange(ref _trie, nextTrie);

            _logger.LogInformation(
                "Public list filter '{NodeName}' rebuilt trie with {DomainCount} domain(s) ({NodeCount} nodes, {EdgeCount} edges).",
                VisibleName ?? nameof(DnsPublicListFilter),
                nextTrie.DomainCount,
                nextTrie.NodeCount,
                nextTrie.EdgeCount);

            return nextTrie.DomainCount;
        }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            if (IsMatch(dnsContext.Domain))
            {
                var verdict = dnsContext.Verdict;
                if (Mode == DomainFilterMode.Allow)
                {
                    verdict.IsAllowed = true;
                }
                else
                {
                    verdict.IsBlocked = true;
                }
                dnsContext.Verdict = verdict;

                if (OnMatch is not null)
                {
                    await OnMatch.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                    return;
                }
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
                StopBackgroundRefresh();
            }

            base.Dispose(disposing);
        }

        private async Task LoadFromDiskCacheAsync()
        {
            var validUrls = Urls
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Select(u => u.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (validUrls.Length == 0 || !Directory.Exists(_cacheDirectory))
            {
                return;
            }

            var patterns = new List<DomainPattern>();
            foreach (var url in validUrls)
            {
                var cachePath = GetCacheFilePath(url);
                if (!File.Exists(cachePath))
                {
                    continue;
                }

                try
                {
                    var text = await File.ReadAllTextAsync(cachePath).ConfigureAwait(false);
                    using var reader = new StringReader(text);
                    patterns.AddRange(DomainListParser.ParseReader(reader, MatchSubdomains));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed reading cached domain list '{CachePath}'.", cachePath);
                }
            }

            if (patterns.Count > 0)
            {
                var trie = FlatDomainTrie.Build(patterns);
                Interlocked.Exchange(ref _trie, trie);
            }
        }

        private async Task RunRefreshLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await RefreshListsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Initial public list refresh failed for '{NodeName}'.", VisibleName ?? nameof(DnsPublicListFilter));
            }

            var intervalHours = Math.Clamp(RefreshIntervalHours, 1, 24);
            using var timer = new PeriodicTimer(TimeSpan.FromHours(intervalHours));
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    try
                    {
                        await RefreshListsAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Scheduled public list refresh failed for '{NodeName}'.", VisibleName ?? nameof(DnsPublicListFilter));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Expected on node disposal
            }
        }

        private async Task<string> FetchListContentAsync(string url, CancellationToken cancellationToken)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                return await File.ReadAllTextAsync(uri.LocalPath, cancellationToken).ConfigureAwait(false);
            }

            var client = _httpClientFactory?.CreateClient() ?? SharedFallbackHttpClient;
            using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }

        private string GetCacheFilePath(string url)
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
            return Path.Combine(_cacheDirectory, $"{hash}.list");
        }

        private void StopBackgroundRefresh()
        {
            CancellationTokenSource? cts;
            lock (_lifecycleLock)
            {
                cts = _refreshCts;
                _refreshCts = null;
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
        }
    }
}
