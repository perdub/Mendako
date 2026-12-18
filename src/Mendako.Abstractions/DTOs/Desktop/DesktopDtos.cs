namespace Mendako.DTOs
{
    public sealed record WindowsAdapterDnsInfo(
        string Name,
        string Description,
        string InterfaceType,
        string Status,
        IReadOnlyList<string> Ipv4DnsServers,
        IReadOnlyList<string> Ipv6DnsServers,
        bool IsPointingToLocalhost);

    public sealed record DesktopDnsBindingStatus(
        bool Supported,
        bool Active,
        IReadOnlyList<string> BoundAdapters,
        string? LastError = null);

    public sealed record DesktopStatusDto(
        string HostMode,
        bool SetupCompleted,
        bool PlainEnabled,
        int PlainPort,
        string ListenAddress,
        bool DnsRunning,
        IReadOnlyList<string> CurrentUpstreams,
        DesktopDnsBindingStatus Binding,
        IReadOnlyList<WindowsAdapterDnsInfo> Adapters);

    public sealed record DesktopSetupRequest(
        bool PlainEnabled,
        int PlainPort,
        string ListenAddress,
        IReadOnlyList<string> Upstreams,
        IReadOnlyList<string> SelectedAdapters,
        bool ApplyToWindowsAdapters);

    public sealed record ApplyDesktopDnsRequest(IReadOnlyList<string> AdapterNames);
}
