using System.Net;
using Mendako.Scripts.Interfaces;

namespace Mendako.Services
{
    public sealed class IpIntelService(
        GeoIpDatabaseStore geoIpStore,
        SpamhausDropStore spamhausStore) : IIpIntelService
    {
        public bool IsGeoIpLoaded => geoIpStore.IsLoaded;

        public int SpamhausPrefixCount => spamhausStore.PrefixCount;

        public IpIntelInfo? Lookup(IPAddress address)
        {
            var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            var geo = geoIpStore.Lookup(normalized);
            var spamhaus = spamhausStore.IsListed(normalized);

            if (geo is null && !spamhaus)
            {
                return null;
            }

            return new IpIntelInfo(
                CountryIso: geo?.CountryIso,
                CountryName: geo?.CountryName,
                CityName: geo?.CityName,
                Asn: geo?.Asn,
                AsOrg: geo?.AsOrg,
                AsDomain: geo?.AsDomain,
                IsProxy: geo?.IsProxy ?? false,
                IsVpn: geo?.IsVpn ?? false,
                IsTor: geo?.IsTor ?? false,
                IsHosting: geo?.IsHosting ?? false,
                IsCdn: geo?.IsCdn ?? false,
                IsSchool: geo?.IsSchool ?? false,
                IsAnonymous: geo?.IsAnonymous ?? false,
                IsSpamhausListed: spamhaus,
                PrefixLength: geo?.PrefixLength ?? 0);
        }

        public bool IsSpamhausListed(IPAddress address)
        {
            var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            return spamhausStore.IsListed(normalized);
        }
    }
}
