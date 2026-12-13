namespace Mendako.Models
{
    public sealed record NetworkInterfaceInfo(
        string Id,
        string Name,
        string Description,
        string Type,
        string Status,
        string? MacAddress,
        IReadOnlyList<string> UnicastAddresses,
        IReadOnlyList<string> GatewayAddresses,
        IReadOnlyList<string> DnsAddresses);
}
