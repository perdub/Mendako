using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Mendako.DTOs;
using Mendako.Repositories;
using Microsoft.Extensions.Caching.Memory;

namespace Mendako.Services
{
    public sealed class IpLookupService(
        IHttpClientFactory httpClientFactory,
        IMemoryCache memoryCache,
        IServiceScopeFactory scopeFactory,
        ILogger<IpLookupService> logger)
    {
        public const string ApiKeySettingKey = "IpLookup:IpApiKey";
        public const string DefaultIpApiKey = "9b15741c389202725979";

        private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(4);

        public async Task<IpLookupInfoDto> LookupAsync(IPAddress rawAddress, CancellationToken cancellationToken = default)
        {
            var address = rawAddress.IsIPv4MappedToIPv6 ? rawAddress.MapToIPv4() : rawAddress;
            var ipText = address.ToString();

            if (IsPrivateOrLoopback(address))
            {
                return new IpLookupInfoDto(
                    Ip: ipText,
                    IsPrivateOrLoopback: true,
                    Rir: null,
                    Hostname: null,
                    IsBogon: true,
                    IsMobile: false,
                    IsSatellite: false,
                    IsAnycast: false,
                    IsCrawler: false,
                    IsDatacenter: false,
                    IsTor: false,
                    IsProxy: false,
                    IsVpn: false,
                    IsAbuser: false,
                    Asn: null,
                    Company: null,
                    Datacenter: null,
                    Location: null,
                    Source: "local");
            }

            var cacheKey = $"iplookup:{ipText}";
            if (memoryCache.TryGetValue<IpLookupInfoDto>(cacheKey, out var cached) && cached is not null)
            {
                return cached;
            }

            var apiKey = await ResolveApiKeyAsync(cancellationToken).ConfigureAwait(false);
            var url = string.IsNullOrWhiteSpace(apiKey)
                ? $"https://api.ipapi.is/?q={Uri.EscapeDataString(ipText)}"
                : $"https://api.ipapi.is/?q={Uri.EscapeDataString(ipText)}&key={Uri.EscapeDataString(apiKey)}";

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(RequestTimeout);

                var client = httpClientFactory.CreateClient(nameof(IpLookupService));
                using var response = await client.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return BuildErrorDto(ipText, $"ipapi.is HTTP {(int)response.StatusCode}");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
                var parsed = ParseIpApiResponse(ipText, doc.RootElement);
                memoryCache.Set(cacheKey, parsed, CacheTtl);
                return parsed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "ipapi.is lookup failed for {Ip}", ipText);
                return BuildErrorDto(ipText, ex.Message);
            }
        }

        private async Task<string> ResolveApiKeyAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
                var entry = await settings.ReadEntry(ApiKeySettingKey, cancellationToken).ConfigureAwait(false);
                if (entry is not null && !string.IsNullOrWhiteSpace(entry.Value))
                {
                    return entry.Value.Trim();
                }
            }
            catch
            {
                // Fall back to default configured key if DB read fails
            }

            return DefaultIpApiKey;
        }

        private static IpLookupInfoDto BuildErrorDto(string ipText, string error) =>
            new(
                Ip: ipText,
                IsPrivateOrLoopback: false,
                Rir: null,
                Hostname: null,
                IsBogon: false,
                IsMobile: false,
                IsSatellite: false,
                IsAnycast: false,
                IsCrawler: false,
                IsDatacenter: false,
                IsTor: false,
                IsProxy: false,
                IsVpn: false,
                IsAbuser: false,
                Asn: null,
                Company: null,
                Datacenter: null,
                Location: null,
                Source: "ipapi.is",
                Error: error);

        private static IpLookupInfoDto ParseIpApiResponse(string fallbackIp, JsonElement root)
        {
            IpLookupAsnDto? asn = null;
            if (root.TryGetProperty("asn", out var asnEl) && asnEl.ValueKind == JsonValueKind.Object)
            {
                asn = new IpLookupAsnDto(
                    Asn: ReadInt64(asnEl, "asn"),
                    Org: ReadString(asnEl, "org"),
                    Route: ReadString(asnEl, "route"),
                    Description: ReadString(asnEl, "descr"),
                    Type: ReadString(asnEl, "type"),
                    Domain: ReadString(asnEl, "domain"),
                    Country: ReadString(asnEl, "country"),
                    Rir: ReadString(asnEl, "rir"));
            }

            IpLookupCompanyDto? company = null;
            if (root.TryGetProperty("company", out var compEl) && compEl.ValueKind == JsonValueKind.Object)
            {
                company = new IpLookupCompanyDto(
                    Name: ReadString(compEl, "name"),
                    Domain: ReadString(compEl, "domain"),
                    Type: ReadString(compEl, "type"),
                    Network: ReadString(compEl, "network"),
                    Netname: ReadString(compEl, "netname"));
            }

            IpLookupDatacenterDto? datacenter = null;
            if (root.TryGetProperty("datacenter", out var dcEl) && dcEl.ValueKind == JsonValueKind.Object)
            {
                datacenter = new IpLookupDatacenterDto(
                    Name: ReadString(dcEl, "datacenter"),
                    Domain: ReadString(dcEl, "domain"),
                    Network: ReadString(dcEl, "network"));
            }

            IpLookupLocationDto? location = null;
            if (root.TryGetProperty("location", out var locEl) && locEl.ValueKind == JsonValueKind.Object)
            {
                location = new IpLookupLocationDto(
                    Continent: ReadString(locEl, "continent"),
                    Country: ReadString(locEl, "country"),
                    CountryCode: ReadString(locEl, "country_code"),
                    State: ReadString(locEl, "state"),
                    City: ReadString(locEl, "city"),
                    Timezone: ReadString(locEl, "timezone"),
                    UtcOffset: ReadString(locEl, "utcoffset"),
                    Latitude: ReadDouble(locEl, "latitude"),
                    Longitude: ReadDouble(locEl, "longitude"),
                    IsEuMember: ReadBool(locEl, "is_eu_member"));
            }

            return new IpLookupInfoDto(
                Ip: ReadString(root, "ip") ?? fallbackIp,
                IsPrivateOrLoopback: false,
                Rir: ReadString(root, "rir"),
                Hostname: ReadString(root, "hostname"),
                IsBogon: ReadBool(root, "is_bogon"),
                IsMobile: ReadBool(root, "is_mobile"),
                IsSatellite: ReadBool(root, "is_satellite"),
                IsAnycast: ReadBool(root, "is_anycast"),
                IsCrawler: ReadBool(root, "is_crawler"),
                IsDatacenter: ReadBool(root, "is_datacenter"),
                IsTor: ReadBool(root, "is_tor"),
                IsProxy: ReadBool(root, "is_proxy"),
                IsVpn: ReadBool(root, "is_vpn"),
                IsAbuser: ReadBool(root, "is_abuser"),
                Asn: asn,
                Company: company,
                Datacenter: datacenter,
                Location: location,
                Source: "ipapi.is",
                Error: ReadString(root, "error"));
        }

        private static string? ReadString(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
                ? val.GetString()
                : null;

        private static bool ReadBool(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out var val) && val.ValueKind is JsonValueKind.True or JsonValueKind.False && val.GetBoolean();

        private static long? ReadInt64(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var num)
                ? num
                : null;

        private static double? ReadDouble(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out var num)
                ? num
                : null;

        private static bool IsPrivateOrLoopback(IPAddress address)
        {
            if (IPAddress.IsLoopback(address))
            {
                return true;
            }

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                Span<byte> bytes = stackalloc byte[4];
                if (!address.TryWriteBytes(bytes, out _))
                {
                    return false;
                }

                return bytes[0] == 10
                    || bytes[0] == 127
                    || bytes[0] == 0
                    || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                    || (bytes[0] == 192 && bytes[1] == 168)
                    || (bytes[0] == 169 && bytes[1] == 254)
                    || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.Equals(IPAddress.IPv6Any))
                {
                    return true;
                }

                Span<byte> bytes = stackalloc byte[16];
                if (address.TryWriteBytes(bytes, out _))
                {
                    // Unique local addresses fc00::/7
                    return (bytes[0] & 0xFE) == 0xFC;
                }
            }

            return false;
        }
    }
}
