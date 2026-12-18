namespace Mendako.Utils
{
    public enum MendakoHostMode
    {
        Vps = 0,
        Desktop = 1,
    }

    public sealed class MendakoHostOptions
    {
        public MendakoHostMode Mode { get; set; } = MendakoHostMode.Vps;

        public bool DisableAuth { get; set; }

        public bool DisableHttps { get; set; }

        public bool PlainDnsOnly { get; set; }

        public int? WebHttpPortOverride { get; set; }

        public bool IsDesktop => Mode == MendakoHostMode.Desktop;
    }

    public interface IDesktopDnsManager
    {
        Task<IReadOnlyList<DTOs.WindowsAdapterDnsInfo>> ListAdaptersAsync(CancellationToken cancellationToken = default);

        Task<DTOs.DesktopDnsBindingStatus> GetStatusAsync(CancellationToken cancellationToken = default);

        Task<DTOs.DesktopDnsBindingStatus> ApplyDnsAsync(IReadOnlyList<string> adapterNames, int dnsPort = 53, CancellationToken cancellationToken = default);

        Task<DTOs.DesktopDnsBindingStatus> RestoreDnsAsync(CancellationToken cancellationToken = default);

        Task RestoreOnStartupIfBackedUpAsync(CancellationToken cancellationToken = default);
    }
}
