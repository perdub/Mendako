using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mendako.DTOs;
using Mendako.Utils;

namespace Mendako.Desktop.Services
{
    [SupportedOSPlatform("windows")]
    public sealed partial class WindowsDnsAdapterManager(ILogger<WindowsDnsAdapterManager> logger) : IDesktopDnsManager
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private readonly SemaphoreSlim _lock = new(1, 1);

        private string BackupFilePath => Path.Combine(AppPaths.DataDirectory, "dns-backup.json");

        public async Task<IReadOnlyList<WindowsAdapterDnsInfo>> ListAdaptersAsync(CancellationToken cancellationToken = default)
        {
            var result = new List<WindowsAdapterDnsInfo>();

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                var props = nic.GetIPProperties();
                var ipv4Dns = new List<string>();
                var ipv6Dns = new List<string>();

                foreach (var addr in props.DnsAddresses)
                {
                    if (addr.AddressFamily == AddressFamily.InterNetwork)
                    {
                        ipv4Dns.Add(addr.ToString());
                    }
                    else if (addr.AddressFamily == AddressFamily.InterNetworkV6 && !addr.IsIPv6SiteLocal)
                    {
                        ipv6Dns.Add(addr.ToString());
                    }
                }

                var pointsLocal = ipv4Dns.Contains("127.0.0.1", StringComparer.Ordinal)
                    || ipv6Dns.Contains("::1", StringComparer.OrdinalIgnoreCase);

                result.Add(new WindowsAdapterDnsInfo(
                    Name: nic.Name,
                    Description: nic.Description,
                    InterfaceType: nic.NetworkInterfaceType.ToString(),
                    Status: nic.OperationalStatus.ToString(),
                    Ipv4DnsServers: ipv4Dns,
                    Ipv6DnsServers: ipv6Dns,
                    IsPointingToLocalhost: pointsLocal));
            }

            await Task.CompletedTask.ConfigureAwait(false);
            return result
                .OrderByDescending(a => a.IsPointingToLocalhost)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public async Task<DesktopDnsBindingStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var backup = await ReadBackupUnsafeAsync(cancellationToken).ConfigureAwait(false);
                if (backup is null || backup.Adapters.Count == 0)
                {
                    return new DesktopDnsBindingStatus(
                        Supported: OperatingSystem.IsWindows(),
                        Active: false,
                        BoundAdapters: []);
                }

                return new DesktopDnsBindingStatus(
                    Supported: OperatingSystem.IsWindows(),
                    Active: true,
                    BoundAdapters: backup.Adapters.Select(a => a.Name).ToList());
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<DesktopDnsBindingStatus> ApplyDnsAsync(
            IReadOnlyList<string> adapterNames,
            int dnsPort = 53,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(adapterNames);

            if (!OperatingSystem.IsWindows())
            {
                return new DesktopDnsBindingStatus(
                    Supported: false,
                    Active: false,
                    BoundAdapters: [],
                    LastError: "Windows DNS switching is only supported on Windows.");
            }

            var requested = adapterNames
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (requested.Count == 0)
            {
                return await RestoreDnsAsync(cancellationToken).ConfigureAwait(false);
            }

            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Always restore any previously bound adapters before applying a fresh selection
                var existingBackup = await ReadBackupUnsafeAsync(cancellationToken).ConfigureAwait(false);
                if (existingBackup is not null && existingBackup.Adapters.Count > 0)
                {
                    await RestoreBackupEntriesUnsafeAsync(existingBackup, cancellationToken).ConfigureAwait(false);
                }

                var capturedEntries = new List<AdapterDnsBackupEntry>();
                foreach (var name in requested)
                {
                    var sanitized = SanitizeAdapterName(name);
                    var (isDhcpV4, ipv4Servers) = await ReadNetshDnsStateAsync(sanitized, ipv6: false, cancellationToken).ConfigureAwait(false);
                    var (isDhcpV6, ipv6Servers) = await ReadNetshDnsStateAsync(sanitized, ipv6: true, cancellationToken).ConfigureAwait(false);

                    capturedEntries.Add(new AdapterDnsBackupEntry(
                        sanitized,
                        isDhcpV4,
                        ipv4Servers,
                        isDhcpV6,
                        ipv6Servers));
                }

                Directory.CreateDirectory(AppPaths.DataDirectory);
                var newBackup = new DnsBackupFile(DateTime.UtcNow, capturedEntries);
                var json = JsonSerializer.Serialize(newBackup, JsonOptions);
                await File.WriteAllTextAsync(BackupFilePath, json, cancellationToken).ConfigureAwait(false);

                string? lastError = null;
                var bound = new List<string>();
                foreach (var entry in capturedEntries)
                {
                    var v4Res = await RunProcessAsync(
                        "netsh",
                        $"interface ipv4 set dnsservers name=\"{entry.Name}\" static 127.0.0.1 primary validate=no",
                        cancellationToken).ConfigureAwait(false);

                    if (v4Res.ExitCode != 0)
                    {
                        lastError = $"Failed to set IPv4 DNS on '{entry.Name}': {v4Res.Output}";
                        logger.LogWarning("Failed to switch IPv4 DNS on {Adapter}: {Error}", entry.Name, v4Res.Output);
                        continue;
                    }

                    // Best-effort IPv6 loopback DNS to prevent IPv6 DNS leaks on dual-stack networks
                    await RunProcessAsync(
                        "netsh",
                        $"interface ipv6 set dnsservers name=\"{entry.Name}\" static ::1 primary validate=no",
                        cancellationToken).ConfigureAwait(false);

                    bound.Add(entry.Name);
                }

                await FlushDnsCacheAsync(cancellationToken).ConfigureAwait(false);

                if (dnsPort != 53 && string.IsNullOrEmpty(lastError))
                {
                    lastError = $"Windows adapter DNS always sends queries to port 53; make sure Plain DNS listens on port 53 (currently configured: {dnsPort}).";
                }

                return new DesktopDnsBindingStatus(
                    Supported: true,
                    Active: bound.Count > 0,
                    BoundAdapters: bound,
                    LastError: lastError);
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<DesktopDnsBindingStatus> RestoreDnsAsync(CancellationToken cancellationToken = default)
        {
            if (!OperatingSystem.IsWindows())
            {
                return new DesktopDnsBindingStatus(Supported: false, Active: false, BoundAdapters: []);
            }

            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var backup = await ReadBackupUnsafeAsync(cancellationToken).ConfigureAwait(false);
                if (backup is null || backup.Adapters.Count == 0)
                {
                    return new DesktopDnsBindingStatus(Supported: true, Active: false, BoundAdapters: []);
                }

                var error = await RestoreBackupEntriesUnsafeAsync(backup, cancellationToken).ConfigureAwait(false);
                return new DesktopDnsBindingStatus(
                    Supported: true,
                    Active: false,
                    BoundAdapters: [],
                    LastError: error);
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task RestoreOnStartupIfBackedUpAsync(CancellationToken cancellationToken = default)
        {
            if (!OperatingSystem.IsWindows() || !File.Exists(BackupFilePath))
            {
                return;
            }

            logger.LogInformation("Found leftover DNS backup file from previous session; restoring original Windows DNS settings.");
            await RestoreDnsAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task<DnsBackupFile?> ReadBackupUnsafeAsync(CancellationToken cancellationToken)
        {
            if (!File.Exists(BackupFilePath))
            {
                return null;
            }

            try
            {
                var json = await File.ReadAllTextAsync(BackupFilePath, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.Deserialize<DnsBackupFile>(json, JsonOptions);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to read Windows DNS backup file.");
                return null;
            }
        }

        private async Task<string?> RestoreBackupEntriesUnsafeAsync(
            DnsBackupFile backup,
            CancellationToken cancellationToken)
        {
            var errors = new List<string>();
            foreach (var entry in backup.Adapters)
            {
                var safeName = SanitizeAdapterName(entry.Name);

                if (entry.IsDhcpV4 || entry.Ipv4Servers.Count == 0)
                {
                    var res = await RunProcessAsync(
                        "netsh",
                        $"interface ipv4 set dnsservers name=\"{safeName}\" source=dhcp",
                        cancellationToken).ConfigureAwait(false);
                    if (res.ExitCode != 0)
                    {
                        errors.Add($"{safeName} IPv4: {res.Output}");
                    }
                }
                else
                {
                    var res = await RunProcessAsync(
                        "netsh",
                        $"interface ipv4 set dnsservers name=\"{safeName}\" static {entry.Ipv4Servers[0]} primary validate=no",
                        cancellationToken).ConfigureAwait(false);
                    if (res.ExitCode != 0)
                    {
                        errors.Add($"{safeName} IPv4: {res.Output}");
                    }

                    for (var i = 1; i < entry.Ipv4Servers.Count; i++)
                    {
                        var idx = (i + 1).ToString(CultureInfo.InvariantCulture);
                        await RunProcessAsync(
                            "netsh",
                            $"interface ipv4 add dnsservers name=\"{safeName}\" {entry.Ipv4Servers[i]} index={idx} validate=no",
                            cancellationToken).ConfigureAwait(false);
                    }
                }

                if (entry.IsDhcpV6 || entry.Ipv6Servers.Count == 0)
                {
                    await RunProcessAsync(
                        "netsh",
                        $"interface ipv6 set dnsservers name=\"{safeName}\" source=dhcp",
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await RunProcessAsync(
                        "netsh",
                        $"interface ipv6 set dnsservers name=\"{safeName}\" static {entry.Ipv6Servers[0]} primary validate=no",
                        cancellationToken).ConfigureAwait(false);

                    for (var i = 1; i < entry.Ipv6Servers.Count; i++)
                    {
                        var idx = (i + 1).ToString(CultureInfo.InvariantCulture);
                        await RunProcessAsync(
                            "netsh",
                            $"interface ipv6 add dnsservers name=\"{safeName}\" {entry.Ipv6Servers[i]} index={idx} validate=no",
                            cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            await FlushDnsCacheAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                if (File.Exists(BackupFilePath))
                {
                    File.Delete(BackupFilePath);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not delete DNS backup file cleanly.");
            }

            return errors.Count > 0 ? string.Join("; ", errors) : null;
        }

        private static async Task<(bool IsDhcp, List<string> Servers)> ReadNetshDnsStateAsync(
            string adapterName,
            bool ipv6,
            CancellationToken cancellationToken)
        {
            var family = ipv6 ? "ipv6" : "ipv4";
            var res = await RunProcessAsync(
                "netsh",
                $"interface {family} show dnsservers name=\"{adapterName}\"",
                cancellationToken).ConfigureAwait(false);

            var isDhcp = res.Output.Contains("DHCP", StringComparison.OrdinalIgnoreCase);
            var servers = new List<string>();
            foreach (var rawToken in res.Output.Split(['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (IPAddress.TryParse(rawToken.Trim(), out var ip))
                {
                    var text = ip.ToString();
                    if (!string.Equals(text, "127.0.0.1", StringComparison.Ordinal)
                        && !string.Equals(text, "::1", StringComparison.Ordinal)
                        && !servers.Contains(text, StringComparer.OrdinalIgnoreCase))
                    {
                        servers.Add(text);
                    }
                }
            }

            return (isDhcp, servers);
        }

        private static Task FlushDnsCacheAsync(CancellationToken cancellationToken)
            => RunProcessAsync("ipconfig", "/flushdns", cancellationToken);

        private static string SanitizeAdapterName(string rawName)
            => rawName.Replace("\"", string.Empty, StringComparison.Ordinal).Trim();

        private static async Task<(int ExitCode, string Output)> RunProcessAsync(
            string fileName,
            string arguments,
            CancellationToken cancellationToken)
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };

            process.Start();
            var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            var stderr = await process.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

            var combined = string.Join(
                " ",
                new[] { stdout.Trim(), stderr.Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));
            return (process.ExitCode, combined);
        }

        private sealed record DnsBackupFile(DateTime SavedAtUtc, List<AdapterDnsBackupEntry> Adapters);

        private sealed record AdapterDnsBackupEntry(
            string Name,
            bool IsDhcpV4,
            List<string> Ipv4Servers,
            bool IsDhcpV6,
            List<string> Ipv6Servers);
    }
}
