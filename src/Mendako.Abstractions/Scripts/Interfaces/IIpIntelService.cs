using System.Net;

namespace Mendako.Scripts.Interfaces
{
    /// <summary>
    /// Snapshot of local IP intelligence returned to C# pipeline scripts from the memory-mapped GeoIP MMDB
    /// and the independent Spamhaus DROP (IPv4 + IPv6) store.
    /// </summary>
    public sealed record IpIntelInfo(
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
        bool IsSpamhausListed,
        int PrefixLength);

    /// <summary>
    /// Provides C# pipeline scripts with fast, zero-external-API lookups against the local GeoIP MMDB
    /// and Spamhaus DROP feeds.
    /// </summary>
    public interface IIpIntelService
    {
        bool IsGeoIpLoaded { get; }

        int SpamhausPrefixCount { get; }

        IpIntelInfo? Lookup(IPAddress address);

        bool IsSpamhausListed(IPAddress address);
    }
}
