using System.Net;
using System.Net.Sockets;
using Mendako.DTOs;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/ip-lookup")]
    public class IpLookupController(
        IpLookupService ipLookupService,
        GeoIpDatabaseStore? geoIpStore = null,
        SpamhausDropStore? spamhausStore = null) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<IpLookupInfoDto>> Lookup(
            [FromQuery] string? ip,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip.Trim(), out var rawAddress))
            {
                return BadRequest(new { error = "A valid IPv4 or IPv6 address is required." });
            }

            var address = rawAddress.IsIPv4MappedToIPv6 ? rawAddress.MapToIPv4() : rawAddress;
            var ipText = address.ToString();

            if (IsPrivateOrLoopback(address))
            {
                return Ok(new IpLookupInfoDto(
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
                    Source: "local"));
            }

            if (geoIpStore is { IsLoaded: true })
            {
                var geo = geoIpStore.Lookup(address);
                var spamhausHit = spamhausStore?.IsListed(address) == true;
                var source = spamhausHit ? "local-mmdb+spamhaus" : "local-mmdb";

                return Ok(new IpLookupInfoDto(
                    Ip: ipText,
                    IsPrivateOrLoopback: false,
                    Rir: null,
                    Hostname: null,
                    IsBogon: false,
                    IsMobile: false,
                    IsSatellite: false,
                    IsAnycast: false,
                    IsCrawler: false,
                    IsDatacenter: geo?.IsHosting ?? false,
                    IsTor: geo?.IsTor ?? false,
                    IsProxy: geo?.IsProxy ?? false,
                    IsVpn: geo?.IsVpn ?? false,
                    IsAbuser: spamhausHit || (geo?.IsAnonymous ?? false),
                    Asn: geo?.Asn is not null || !string.IsNullOrEmpty(geo?.AsOrg)
                        ? new IpLookupAsnDto(
                            Asn: geo.Asn,
                            Org: geo.AsOrg,
                            Route: geo.PrefixLength > 0 ? $"{ipText}/{geo.PrefixLength}" : null,
                            Description: null,
                            Type: geo.IsHosting ? "hosting" : geo.IsCdn ? "cdn" : geo.IsSchool ? "education" : null,
                            Domain: geo.AsDomain,
                            Country: geo.CountryIso,
                            Rir: null)
                        : null,
                    Company: !string.IsNullOrEmpty(geo?.AsOrg)
                        ? new IpLookupCompanyDto(geo.AsOrg, geo.AsDomain, null, null, null)
                        : null,
                    Datacenter: geo?.IsHosting == true && !string.IsNullOrEmpty(geo.AsOrg)
                        ? new IpLookupDatacenterDto(geo.AsOrg, geo.AsDomain, null)
                        : null,
                    Location: geo is not null && (!string.IsNullOrEmpty(geo.CountryIso) || !string.IsNullOrEmpty(geo.CityName))
                        ? new IpLookupLocationDto(
                            Continent: null,
                            Country: geo.CountryName,
                            CountryCode: geo.CountryIso,
                            State: null,
                            City: geo.CityName,
                            Timezone: null,
                            UtcOffset: null,
                            Latitude: null,
                            Longitude: null,
                            IsEuMember: false)
                        : null,
                    Source: source));
            }

            // Fallback to external ipapi.is only while the local MMDB is not downloaded yet.
            var result = await ipLookupService.LookupAsync(address, cancellationToken).ConfigureAwait(false);
            return Ok(result);
        }

        private static bool IsPrivateOrLoopback(IPAddress address)
        {
            if (IPAddress.IsLoopback(address))
            {
                return true;
            }

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                Span<byte> b = stackalloc byte[4];
                if (!address.TryWriteBytes(b, out _))
                {
                    return false;
                }

                return b[0] == 10
                    || b[0] == 127
                    || b[0] == 0
                    || (b[0] == 169 && b[1] == 254)
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal)
                {
                    return true;
                }

                Span<byte> b = stackalloc byte[16];
                if (address.TryWriteBytes(b, out _))
                {
                    return (b[0] & 0xFE) == 0xFC;
                }
            }

            return false;
        }
    }
}
