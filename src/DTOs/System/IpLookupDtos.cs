namespace Mendako.DTOs
{
    public record IpLookupAsnDto(
        long? Asn,
        string? Org,
        string? Route,
        string? Description,
        string? Type,
        string? Domain,
        string? Country,
        string? Rir);

    public record IpLookupCompanyDto(
        string? Name,
        string? Domain,
        string? Type,
        string? Network,
        string? Netname);

    public record IpLookupDatacenterDto(
        string? Name,
        string? Domain,
        string? Network);

    public record IpLookupLocationDto(
        string? Continent,
        string? Country,
        string? CountryCode,
        string? State,
        string? City,
        string? Timezone,
        string? UtcOffset,
        double? Latitude,
        double? Longitude,
        bool IsEuMember);

    public record IpLookupInfoDto(
        string Ip,
        bool IsPrivateOrLoopback,
        string? Rir,
        string? Hostname,
        bool IsBogon,
        bool IsMobile,
        bool IsSatellite,
        bool IsAnycast,
        bool IsCrawler,
        bool IsDatacenter,
        bool IsTor,
        bool IsProxy,
        bool IsVpn,
        bool IsAbuser,
        IpLookupAsnDto? Asn,
        IpLookupCompanyDto? Company,
        IpLookupDatacenterDto? Datacenter,
        IpLookupLocationDto? Location,
        string Source,
        string? Error = null);
}
