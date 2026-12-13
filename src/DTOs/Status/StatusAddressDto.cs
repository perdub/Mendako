namespace Mendako.DTOs
{
    public sealed record StatusAddressDto(
        string Address,
        int PrefixLength,
        string Family,
        string Scope);
}
