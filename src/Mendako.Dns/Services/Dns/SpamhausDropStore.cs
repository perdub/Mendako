using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Mendako.Utils;

namespace Mendako.Services
{
    /// <summary>
    /// Maintains an independent, lightweight, atomically swapped Spamhaus DROP (v4 + v6) CIDR set.
    /// Kept separate from GeoIP MMDB so it refreshes rapidly with minimal memory overhead.
    /// </summary>
    public sealed class SpamhausDropStore : IHostedService, IDisposable
    {
        public const string DropV4Url = "https://www.spamhaus.org/drop/drop_v4.json";
        public const string DropV6Url = "https://www.spamhaus.org/drop/drop_v6.json";

        private static readonly HttpClient SharedHttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(30),
        };

        private readonly ILogger<SpamhausDropStore> _logger;
        private readonly IHttpClientFactory? _httpClientFactory;
        private readonly string _cacheDirectory;
        private readonly string _v4CachePath;
        private readonly string _v6CachePath;
        private readonly SemaphoreSlim _updateLock = new(1, 1);

        private DropSnapshot _snapshot = DropSnapshot.Empty;
        private CancellationTokenSource? _backgroundCts;
        private Task? _backgroundTask;

        public int PrefixCount => Volatile.Read(ref _snapshot).TotalCount;

        public DateTime? LastUpdatedUtc => Volatile.Read(ref _snapshot).UpdatedAtUtc;

        public string? LastError { get; private set; }

        public SpamhausDropStore(
            ILogger<SpamhausDropStore> logger,
            IHttpClientFactory? httpClientFactory = null)
        {
            _logger = logger;
            _httpClientFactory = httpClientFactory;
            _cacheDirectory = Path.Combine(AppPaths.DataDirectory, "spamhaus");
            _v4CachePath = Path.Combine(_cacheDirectory, "drop_v4.json");
            _v6CachePath = Path.Combine(_cacheDirectory, "drop_v6.json");
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(_cacheDirectory);

            if (File.Exists(_v4CachePath) || File.Exists(_v6CachePath))
            {
                try
                {
                    await LoadFromCacheAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    _logger.LogWarning(ex, "Failed to load cached Spamhaus DROP lists.");
                }
            }

            _backgroundCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _backgroundTask = RunRefreshLoopAsync(_backgroundCts.Token);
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
            _updateLock.Dispose();
        }

        public bool IsListed(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            var snapshot = Volatile.Read(ref _snapshot);
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                Span<byte> buf = stackalloc byte[4];
                if (!address.TryWriteBytes(buf, out _)) return false;
                var key = BinaryPrimitives.ReadUInt32BigEndian(buf);
                return ContainsV4(snapshot.V4, key);
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                Span<byte> buf = stackalloc byte[16];
                if (!address.TryWriteBytes(buf, out _)) return false;
                var key = BinaryPrimitives.ReadUInt128BigEndian(buf);
                return ContainsV6(snapshot.V6, key);
            }

            return false;
        }

        public async Task UpdateAsync(CancellationToken cancellationToken = default)
        {
            await _updateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(_cacheDirectory);
                var client = _httpClientFactory?.CreateClient(nameof(SpamhausDropStore)) ?? SharedHttpClient;

                await DownloadFileAsync(client, DropV4Url, _v4CachePath, cancellationToken).ConfigureAwait(false);
                await DownloadFileAsync(client, DropV6Url, _v6CachePath, cancellationToken).ConfigureAwait(false);
                await LoadFromCacheAsync(cancellationToken).ConfigureAwait(false);
                LastError = null;
                _logger.LogInformation("Updated Spamhaus DROP lists ({Count} prefixes).", PrefixCount);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _logger.LogWarning(ex, "Failed to refresh Spamhaus DROP lists.");
            }
            finally
            {
                _updateLock.Release();
            }
        }

        private async Task RunRefreshLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                while (!cancellationToken.IsCancellationRequested)
                {
                    if (!LastUpdatedUtc.HasValue || DateTime.UtcNow - LastUpdatedUtc.Value >= TimeSpan.FromHours(12))
                    {
                        await UpdateAsync(cancellationToken).ConfigureAwait(false);
                    }

                    await Task.Delay(TimeSpan.FromHours(6), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Expected on shutdown
            }
        }

        private static async Task DownloadFileAsync(HttpClient client, string url, string destination, CancellationToken ct)
        {
            var content = await client.GetStringAsync(url, ct).ConfigureAwait(false);
            var tempPath = $"{destination}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllTextAsync(tempPath, content, ct).ConfigureAwait(false);
            File.Move(tempPath, destination, overwrite: true);
        }

        private async Task LoadFromCacheAsync(CancellationToken ct)
        {
            var v4 = new List<RangeV4>(2048);
            var v6 = new List<RangeV6>(1024);

            if (File.Exists(_v4CachePath))
            {
                foreach (var line in await File.ReadAllLinesAsync(_v4CachePath, ct).ConfigureAwait(false))
                {
                    TryParseDropLine(line, v4, v6);
                }
            }

            if (File.Exists(_v6CachePath))
            {
                foreach (var line in await File.ReadAllLinesAsync(_v6CachePath, ct).ConfigureAwait(false))
                {
                    TryParseDropLine(line, v4, v6);
                }
            }

            var arr4 = v4.ToArray();
            var arr6 = v6.ToArray();
            Array.Sort(arr4, static (a, b) => a.Start.CompareTo(b.Start));
            Array.Sort(arr6, static (a, b) => a.Start.CompareTo(b.Start));
            Interlocked.Exchange(ref _snapshot, new DropSnapshot(arr4, arr6, DateTime.UtcNow));
        }

        private static void TryParseDropLine(string line, List<RangeV4> v4, List<RangeV6> v6)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] != '{')
            {
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (!doc.RootElement.TryGetProperty("cidr", out var cidrProp) || cidrProp.ValueKind != JsonValueKind.String)
                {
                    return;
                }

                var cidrStr = cidrProp.GetString();
                if (string.IsNullOrWhiteSpace(cidrStr) || !IPNetwork.TryParse(cidrStr, out var network))
                {
                    return;
                }

                if (network.BaseAddress.AddressFamily == AddressFamily.InterNetwork)
                {
                    Span<byte> buf = stackalloc byte[4];
                    if (network.BaseAddress.TryWriteBytes(buf, out _))
                    {
                        var start = BinaryPrimitives.ReadUInt32BigEndian(buf);
                        var mask = network.PrefixLength == 0 ? 0u : uint.MaxValue << (32 - network.PrefixLength);
                        var maskedStart = start & mask;
                        var end = maskedStart | ~mask;
                        v4.Add(new RangeV4(maskedStart, end));
                    }
                }
                else if (network.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    Span<byte> buf = stackalloc byte[16];
                    if (network.BaseAddress.TryWriteBytes(buf, out _))
                    {
                        var start = BinaryPrimitives.ReadUInt128BigEndian(buf);
                        UInt128 mask = network.PrefixLength == 0
                            ? UInt128.Zero
                            : UInt128.MaxValue << (128 - network.PrefixLength);
                        var maskedStart = start & mask;
                        var end = maskedStart | ~mask;
                        v6.Add(new RangeV6(maskedStart, end));
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed NDJSON entries
            }
        }

        private static bool ContainsV4(RangeV4[] ranges, uint key)
        {
            var lo = 0;
            var hi = ranges.Length - 1;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                var r = ranges[mid];
                if (key < r.Start) hi = mid - 1;
                else if (key > r.End) lo = mid + 1;
                else return true;
            }

            return false;
        }

        private static bool ContainsV6(RangeV6[] ranges, UInt128 key)
        {
            var lo = 0;
            var hi = ranges.Length - 1;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                var r = ranges[mid];
                if (key < r.Start) hi = mid - 1;
                else if (key > r.End) lo = mid + 1;
                else return true;
            }

            return false;
        }

        private readonly record struct RangeV4(uint Start, uint End);

        private readonly record struct RangeV6(UInt128 Start, UInt128 End);

        private sealed record DropSnapshot(RangeV4[] V4, RangeV6[] V6, DateTime? UpdatedAtUtc)
        {
            public static DropSnapshot Empty { get; } = new([], [], null);

            public int TotalCount => V4.Length + V6.Length;
        }
    }
}
