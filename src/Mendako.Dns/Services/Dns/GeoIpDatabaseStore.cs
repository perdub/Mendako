using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using MaxMind.Db;
using Mendako.Utils;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Services
{
    public sealed record GeoIpLookupResult(
        string? CountryIso,
        string? CountryName,
        string? CityName,
        uint? Asn,
        string? AsOrg,
        string? AsDomain,
        bool IsProxy,
        bool IsVpn,
        bool IsTor,
        bool IsHosting,
        bool IsCdn,
        bool IsSchool,
        bool IsAnonymous,
        int PrefixLength);

    /// <summary>
    /// Memory-mapped MaxMind DB reader backed by the slim perdub/Merged-IP-Data release
    /// (country, English city name, ASN/provider, and proxy/VPN/Tor/hosting flags).
    /// Supports configurable URL (Settings key: geoip_mmdb_url), SHA-256 sidecar / ETag conditional checks
    /// so unchanged databases are never re-downloaded, and atomic reader swaps on update.
    /// </summary>
    public sealed class GeoIpDatabaseStore : IHostedService, IDisposable
    {
        public const string SettingKeyUrl = "geoip_mmdb_url";

        public const string DefaultDatabaseUrl =
            "https://github.com/perdub/Merged-IP-Data/releases/latest/download/Merged-IP.mmdb";

        private static readonly HttpClient SharedHttpClient = new()
        {
            Timeout = TimeSpan.FromMinutes(3),
        };

        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<GeoIpDatabaseStore> _logger;
        private readonly IHttpClientFactory? _httpClientFactory;
        private readonly string _cacheDirectory;
        private readonly string _activeFilePath;
        private readonly string _metaFilePath;
        private readonly SemaphoreSlim _updateLock = new(1, 1);

        private Reader? _reader;
        private DateTime? _lastUpdatedUtc;
        private string? _lastError;
        private CachedMeta _meta = new();
        private CancellationTokenSource? _backgroundCts;
        private Task? _backgroundTask;
        private int _version;

        public bool IsLoaded => Volatile.Read(ref _reader) is not null;

        public DateTime? LastUpdatedUtc => _lastUpdatedUtc;

        public string? LastError => _lastError;

        public GeoIpDatabaseStore(
            IServiceProvider serviceProvider,
            ILogger<GeoIpDatabaseStore> logger,
            IHttpClientFactory? httpClientFactory = null)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
            _httpClientFactory = httpClientFactory;
            _cacheDirectory = Path.Combine(AppPaths.DataDirectory, "geoip");
            _activeFilePath = Path.Combine(_cacheDirectory, "Merged-IP.mmdb");
            _metaFilePath = Path.Combine(_cacheDirectory, "Merged-IP.meta.json");
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(_cacheDirectory);
            _meta = LoadMeta();

            if (File.Exists(_activeFilePath))
            {
                try
                {
                    OpenDatabaseFile(_activeFilePath, File.GetLastWriteTimeUtc(_activeFilePath));
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _logger.LogWarning(ex, "Failed to open cached GeoIP MMDB at {Path}.", _activeFilePath);
                }
            }

            _backgroundCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _backgroundTask = RunBackgroundLoopAsync(_backgroundCts.Token);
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
            var old = Interlocked.Exchange(ref _reader, null);
            old?.Dispose();
            _updateLock.Dispose();
        }

        public GeoIpLookupResult? Lookup(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            var reader = Volatile.Read(ref _reader);
            if (reader is null)
            {
                return null;
            }

            try
            {
                var raw = reader.Find<Dictionary<string, object?>>(address, out var prefixLength);
                if (raw is null)
                {
                    return null;
                }

                string? countryIso = null;
                string? countryName = null;
                if (TryGetMap(raw, "country", out var countryMap))
                {
                    countryIso = GetString(countryMap, "iso_code");
                    countryName = GetEnglishName(countryMap);
                }

                string? cityName = null;
                if (TryGetMap(raw, "city", out var cityMap))
                {
                    cityName = GetEnglishName(cityMap);
                }

                uint? asn = null;
                string? asOrg = null;
                string? asDomain = null;
                if (TryGetMap(raw, "asn", out var asnMap))
                {
                    asn = GetUInt32(asnMap, "autonomous_system_number");
                    asOrg = GetString(asnMap, "autonomous_system_organization");
                    asDomain = GetString(asnMap, "as_domain");
                }

                var isProxy = false;
                var isVpn = false;
                var isTor = false;
                var isHosting = false;
                var isCdn = false;
                var isSchool = false;
                var isAnonymous = false;
                if (TryGetMap(raw, "proxy", out var proxyMap))
                {
                    isProxy = GetBool(proxyMap, "is_proxy");
                    isVpn = GetBool(proxyMap, "is_vpn");
                    isTor = GetBool(proxyMap, "is_tor");
                    isHosting = GetBool(proxyMap, "is_hosting");
                    isCdn = GetBool(proxyMap, "is_cdn");
                    isSchool = GetBool(proxyMap, "is_school");
                    isAnonymous = GetBool(proxyMap, "is_anonymous");
                }

                return new GeoIpLookupResult(
                    countryIso,
                    countryName,
                    cityName,
                    asn,
                    asOrg,
                    asDomain,
                    isProxy,
                    isVpn,
                    isTor,
                    isHosting,
                    isCdn,
                    isSchool,
                    isAnonymous,
                    prefixLength);
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
            catch (InvalidDatabaseException)
            {
                return null;
            }
        }

        public async Task UpdateDatabaseAsync(string? customUrl = null, CancellationToken cancellationToken = default)
        {
            await _updateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(_cacheDirectory);
                var configuredUrl = await ResolveConfiguredUrlAsync(customUrl, cancellationToken).ConfigureAwait(false);
                var client = _httpClientFactory?.CreateClient(nameof(GeoIpDatabaseStore)) ?? SharedHttpClient;
                var sameUrl = string.Equals(_meta.Url, configuredUrl, StringComparison.OrdinalIgnoreCase);

                // 1) Try SHA-256 sidecar first so we avoid downloading a multi-megabyte MMDB when unchanged.
                var remoteSha256 = await TryFetchRemoteSha256Async(client, configuredUrl, cancellationToken).ConfigureAwait(false);
                if (IsLoaded
                    && sameUrl
                    && !string.IsNullOrEmpty(remoteSha256)
                    && string.Equals(_meta.Sha256, remoteSha256, StringComparison.OrdinalIgnoreCase))
                {
                    _lastUpdatedUtc = DateTime.UtcNow;
                    _meta = _meta with { CheckedAtUtc = DateTime.UtcNow };
                    SaveMeta(_meta);
                    _logger.LogDebug("GeoIP MMDB SHA-256 unchanged ({Hash}); skipping download.", remoteSha256[..Math.Min(12, remoteSha256.Length)]);
                    return;
                }

                // 2) Conditional GET using ETag / Last-Modified when URL matches cached file.
                using var request = new HttpRequestMessage(HttpMethod.Get, configuredUrl);
                if (IsLoaded && sameUrl)
                {
                    if (!string.IsNullOrWhiteSpace(_meta.ETag) && EntityTagHeaderValue.TryParse(_meta.ETag, out var etag))
                    {
                        request.Headers.IfNoneMatch.Add(etag);
                    }

                    if (_meta.RemoteLastModified.HasValue)
                    {
                        request.Headers.IfModifiedSince = _meta.RemoteLastModified.Value;
                    }
                }

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    _lastUpdatedUtc = DateTime.UtcNow;
                    _meta = _meta with { CheckedAtUtc = DateTime.UtcNow };
                    SaveMeta(_meta);
                    _logger.LogDebug("GeoIP MMDB returned 304 Not Modified; skipping download.");
                    return;
                }

                response.EnsureSuccessStatusCode();

                // Write to a versioned file so an active memory-mapped Reader on Windows never blocks replacement.
                var nextVer = Interlocked.Increment(ref _version);
                var stagedPath = Path.Combine(_cacheDirectory, $"Merged-IP.v{nextVer}.mmdb");
                string computedHash;
                long size;

                await using (var target = File.Create(stagedPath))
                await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buffer = new byte[81920];
                    int read;
                    size = 0;
                    while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        sha.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        size += read;
                    }

                    computedHash = Convert.ToHexStringLower(sha.GetHashAndReset());
                }

                if (size < 100_000)
                {
                    File.Delete(stagedPath);
                    throw new InvalidDataException($"Downloaded GeoIP MMDB is too small ({size} bytes).");
                }

                if (IsLoaded && sameUrl && string.Equals(_meta.Sha256, computedHash, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(stagedPath);
                    _lastUpdatedUtc = DateTime.UtcNow;
                    _meta = _meta with { CheckedAtUtc = DateTime.UtcNow };
                    SaveMeta(_meta);
                    return;
                }

                OpenDatabaseFile(stagedPath, DateTime.UtcNow);
                _lastError = null;
                _meta = new CachedMeta(
                    Url: configuredUrl,
                    Sha256: computedHash,
                    ETag: response.Headers.ETag?.ToString(),
                    RemoteLastModified: response.Content.Headers.LastModified,
                    CheckedAtUtc: DateTime.UtcNow);
                SaveMeta(_meta);

                _logger.LogInformation("Updated GeoIP MMDB from {Url} ({SizeMb:F1} MB, sha256={Hash}).",
                    configuredUrl,
                    size / 1024.0 / 1024.0,
                    computedHash[..12]);

                // Best-effort copy to canonical path for cold restarts when not locked.
                try
                {
                    File.Copy(stagedPath, _activeFilePath, overwrite: true);
                }
                catch (IOException)
                {
                    // Active reader on Windows may still hold the canonical file until retired.
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _logger.LogWarning(ex, "Failed to update GeoIP MMDB.");
            }
            finally
            {
                _updateLock.Release();
            }
        }

        private async Task<string> ResolveConfiguredUrlAsync(string? overrideUrl, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(overrideUrl))
            {
                return overrideUrl.Trim();
            }

            try
            {
                await using var scope = _serviceProvider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var setting = await db.Settings
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Key == SettingKeyUrl, ct)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(setting?.Value))
                {
                    return setting.Value.Trim();
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to read '{Key}' setting; falling back to default GeoIP URL.", SettingKeyUrl);
            }

            return DefaultDatabaseUrl;
        }

        private static async Task<string?> TryFetchRemoteSha256Async(HttpClient client, string databaseUrl, CancellationToken ct)
        {
            try
            {
                var checksumUrl = $"{databaseUrl}.sha256";
                using var resp = await client.GetAsync(checksumUrl, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return null;
                }

                var text = (await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
                var firstToken = text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                return firstToken is { Length: 64 } ? firstToken.ToLowerInvariant() : null;
            }
            catch
            {
                return null;
            }
        }

        private CachedMeta LoadMeta()
        {
            try
            {
                if (!File.Exists(_metaFilePath))
                {
                    return new CachedMeta();
                }

                var json = File.ReadAllText(_metaFilePath);
                return JsonSerializer.Deserialize<CachedMeta>(json) ?? new CachedMeta();
            }
            catch
            {
                return new CachedMeta();
            }
        }

        private void SaveMeta(CachedMeta meta)
        {
            try
            {
                File.WriteAllText(_metaFilePath, JsonSerializer.Serialize(meta));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to persist GeoIP metadata file.");
            }
        }

        private void OpenDatabaseFile(string path, DateTime updatedAtUtc)
        {
            var nextReader = new Reader(path, FileAccessMode.MemoryMapped);
            var previousReader = Interlocked.Exchange(ref _reader, nextReader);
            _lastUpdatedUtc = updatedAtUtc;

            if (previousReader is not null)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    previousReader.Dispose();
                });
            }
        }

        private async Task RunBackgroundLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

                while (!cancellationToken.IsCancellationRequested)
                {
                    if (!IsLoaded || !_meta.CheckedAtUtc.HasValue || DateTime.UtcNow - _meta.CheckedAtUtc.Value >= TimeSpan.FromHours(24))
                    {
                        await UpdateDatabaseAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    }

                    await Task.Delay(TimeSpan.FromHours(6), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Expected on shutdown
            }
        }

        private static bool TryGetMap(IDictionary<string, object?> dict, string key, out IDictionary<string, object?> map)
        {
            if (dict.TryGetValue(key, out var val) && val is IDictionary<string, object?> nested)
            {
                map = nested;
                return true;
            }

            map = null!;
            return false;
        }

        private static string? GetEnglishName(IDictionary<string, object?> section)
        {
            return TryGetMap(section, "names", out var names) ? GetString(names, "en") : null;
        }

        private static string? GetString(IDictionary<string, object?> dict, string key)
        {
            return dict.TryGetValue(key, out var val) ? val as string : null;
        }

        private static bool GetBool(IDictionary<string, object?> dict, string key)
        {
            return dict.TryGetValue(key, out var val) && val is bool b && b;
        }

        private static uint? GetUInt32(IDictionary<string, object?> dict, string key)
        {
            if (!dict.TryGetValue(key, out var val) || val is null)
            {
                return null;
            }

            return val switch
            {
                uint u => u,
                int i when i > 0 => (uint)i,
                ulong ul when ul <= uint.MaxValue => (uint)ul,
                long l when l > 0 && l <= uint.MaxValue => (uint)l,
                _ => null,
            };
        }

        private sealed record CachedMeta(
            string? Url = null,
            string? Sha256 = null,
            string? ETag = null,
            DateTimeOffset? RemoteLastModified = null,
            DateTime? CheckedAtUtc = null);
    }
}
