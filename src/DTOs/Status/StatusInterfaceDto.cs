namespace Mendako.DTOs
{
    public sealed record StatusInterfaceDto(
        string Name,
        string Description,
        string Type,
        string Status,
        string Category,
        bool IsVirtual,
        IReadOnlyList<StatusAddressDto> Addresses);
}
