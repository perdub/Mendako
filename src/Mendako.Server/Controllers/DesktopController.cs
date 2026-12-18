using System.Text.Json;
using Mendako.DTOs;
using Mendako.Repositories;
using Mendako.Scripts;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Mendako.Utils;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/desktop")]
    public sealed class DesktopController(
        SettingsRepository settingsRepository,
        DnsListenService dnsListenService,
        GraphManager<DnsScript> graphManager,
        MendakoHostOptions? hostOptions = null,
        IDesktopDnsManager? dnsManager = null) : ControllerBase
    {
        public const string DesktopSetupCompletedKey = "desktop_setup_completed";
        public const string DesktopSelectedAdaptersKey = "desktop_selected_adapters";

        [HttpGet("status")]
        public async Task<ActionResult<DesktopStatusDto>> GetStatus(CancellationToken cancellationToken)
        {
            var setupCompleted = string.Equals(
                await settingsRepository.Read(DesktopSetupCompletedKey).ConfigureAwait(false),
                "true",
                StringComparison.OrdinalIgnoreCase);

            var plainRaw = await settingsRepository.Read("dns_plain_enabled").ConfigureAwait(false);
            var plainEnabled = string.IsNullOrWhiteSpace(plainRaw)
                || string.Equals(plainRaw, "true", StringComparison.OrdinalIgnoreCase);

            var portRaw = await settingsRepository.Read("dns_port").ConfigureAwait(false);
            var plainPort = int.TryParse(portRaw, out var parsedPort) && parsedPort is >= 1 and <= 65535
                ? parsedPort
                : 53;

            var listenAddress = await settingsRepository.Read("dns_listen_address").ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(listenAddress))
            {
                listenAddress = "127.0.0.1";
            }

            var currentUpstreams = graphManager.CurrentGraph.Instances
                .Select(i => i.Script)
                .OfType<DnsMultiUpstream>()
                .FirstOrDefault()?.Upstreams ?? [];

            var adapters = dnsManager is not null
                ? await dnsManager.ListAdaptersAsync(cancellationToken).ConfigureAwait(false)
                : [];

            var binding = dnsManager is not null
                ? await dnsManager.GetStatusAsync(cancellationToken).ConfigureAwait(false)
                : new DesktopDnsBindingStatus(Supported: false, Active: false, BoundAdapters: []);

            return Ok(new DesktopStatusDto(
                HostMode: hostOptions?.IsDesktop == true ? "desktop" : "vps",
                SetupCompleted: setupCompleted,
                PlainEnabled: plainEnabled,
                PlainPort: plainPort,
                ListenAddress: listenAddress,
                DnsRunning: dnsListenService.IsRunning,
                CurrentUpstreams: currentUpstreams,
                Binding: binding,
                Adapters: adapters));
        }

        [HttpPost("setup")]
        public async Task<ActionResult<DesktopStatusDto>> CompleteSetup(
            [FromBody] DesktopSetupRequest request,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            var port = request.PlainPort is >= 1 and <= 65535 ? request.PlainPort : 53;
            var listenAddress = string.IsNullOrWhiteSpace(request.ListenAddress)
                ? "127.0.0.1"
                : request.ListenAddress.Trim();

            await settingsRepository.Write("dns_plain_enabled", request.PlainEnabled ? "true" : "false").ConfigureAwait(false);
            await settingsRepository.Write("dns_port", port.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
            await settingsRepository.Write("dns_listen_address", listenAddress).ConfigureAwait(false);
            await settingsRepository.Write("dns_dot_enabled", "false").ConfigureAwait(false);
            await settingsRepository.Write("dns_doq_enabled", "false").ConfigureAwait(false);
            await settingsRepository.Write("doh_enabled", "false").ConfigureAwait(false);
            await settingsRepository.Write(DesktopSelectedAdaptersKey, JsonSerializer.Serialize(request.SelectedAdapters ?? [])).ConfigureAwait(false);
            await settingsRepository.Write(DesktopSetupCompletedKey, "true").ConfigureAwait(false);

            if (request.Upstreams is { Count: > 0 })
            {
                var graph = graphManager.CurrentGraph;
                var upstreamNode = graph.Instances
                    .Select(i => i.Script)
                    .OfType<DnsMultiUpstream>()
                    .FirstOrDefault();

                if (upstreamNode is not null)
                {
                    upstreamNode.Upstreams = request.Upstreams
                        .Where(u => !string.IsNullOrWhiteSpace(u))
                        .Select(u => u.Trim())
                        .ToArray();
                    await graphManager.SaveGraphAsync(graph, cancellationToken).ConfigureAwait(false);
                }
            }

            await dnsListenService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false);

            if (dnsManager is not null && request.ApplyToWindowsAdapters && request.SelectedAdapters is { Count: > 0 })
            {
                await dnsManager.ApplyDnsAsync(request.SelectedAdapters, port, cancellationToken).ConfigureAwait(false);
            }

            return await GetStatus(cancellationToken).ConfigureAwait(false);
        }

        [HttpPost("dns/apply")]
        public async Task<ActionResult<DesktopDnsBindingStatus>> ApplyDns(
            [FromBody] ApplyDesktopDnsRequest request,
            CancellationToken cancellationToken)
        {
            if (dnsManager is null)
            {
                return Ok(new DesktopDnsBindingStatus(Supported: false, Active: false, BoundAdapters: [], LastError: "Windows DNS adapter manager is only available in Desktop mode."));
            }

            var portRaw = await settingsRepository.Read("dns_port").ConfigureAwait(false);
            var port = int.TryParse(portRaw, out var parsed) ? parsed : 53;
            await settingsRepository.Write(DesktopSelectedAdaptersKey, JsonSerializer.Serialize(request.AdapterNames ?? [])).ConfigureAwait(false);
            var result = await dnsManager.ApplyDnsAsync(request.AdapterNames ?? [], port, cancellationToken).ConfigureAwait(false);
            return Ok(result);
        }

        [HttpPost("dns/restore")]
        public async Task<ActionResult<DesktopDnsBindingStatus>> RestoreDns(CancellationToken cancellationToken)
        {
            if (dnsManager is null)
            {
                return Ok(new DesktopDnsBindingStatus(Supported: false, Active: false, BoundAdapters: []));
            }

            var result = await dnsManager.RestoreDnsAsync(cancellationToken).ConfigureAwait(false);
            return Ok(result);
        }
    }
}
