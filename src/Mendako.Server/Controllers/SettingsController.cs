using Mendako.DTOs;
using Mendako.Repositories;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/settings")]
    public class SettingsController(
        SettingsRepository settingsRepository,
        DnsListenService? dnsListenService = null,
        RuntimeMetricsState? runtimeMetricsState = null,
        DnsQueryLogStore? dnsQueryLogStore = null,
        InMemoryLogStore? inMemoryLogStore = null) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<IReadOnlyList<SettingDto>>> GetAll(CancellationToken cancellationToken)
        {
            var items = await settingsRepository.ReadAll(cancellationToken).ConfigureAwait(false);
            var result = items
                .Where(x => !string.Equals(x.Key, AuthService.PasswordHashSettingKey, StringComparison.Ordinal)
                    && !string.Equals(x.Key, AuthService.SessionSecretSettingKey, StringComparison.Ordinal))
                .Select(x => new SettingDto(x.Key, x.Value, x.UpdatedAtUtc))
                .ToList();

            return Ok(result);
        }

        [HttpGet("{key}/get")]
        public async Task<ActionResult<SettingDto>> Get(string key, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return BadRequest();
            }

            if (IsProtectedAuthKey(key))
            {
                return NotFound();
            }

            var entry = await settingsRepository.ReadEntry(key, cancellationToken).ConfigureAwait(false);
            if (entry is null)
            {
                return NotFound();
            }

            return Ok(new SettingDto(entry.Key, entry.Value, entry.UpdatedAtUtc));
        }

        [HttpPost("{key}/set")]
        [HttpPut("{key}/set")]
        public async Task<ActionResult<SettingDto>> Set(
            string key,
            [FromBody] SetSettingRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return BadRequest();
            }

            if (IsProtectedAuthKey(key))
            {
                return BadRequest(new { error = "Auth settings must be managed via /api/auth." });
            }

            await settingsRepository.Write(key, request.Value ?? string.Empty).ConfigureAwait(false);
            if (string.Equals(key, RuntimeMetricsState.SettingKey, StringComparison.Ordinal))
            {
                runtimeMetricsState?.SetEnabled(RuntimeMetricsState.ParseBool(request.Value, fallback: true));
            }
            else if (string.Equals(key, DnsQueryLogStore.CapacitySettingKey, StringComparison.Ordinal)
                && int.TryParse(request.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var dnsBuf))
            {
                dnsQueryLogStore?.Resize(dnsBuf);
            }
            else if (string.Equals(key, InMemoryLogStore.CapacitySettingKey, StringComparison.Ordinal)
                && int.TryParse(request.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var sysBuf))
            {
                inMemoryLogStore?.Resize(sysBuf);
            }
            var updated = await settingsRepository.ReadEntry(key, cancellationToken).ConfigureAwait(false);

            return Ok(new SettingDto(key, updated?.Value ?? request.Value, updated?.UpdatedAtUtc));
        }

        [HttpPost("dns/reload")]
        public async Task<IActionResult> ReloadDns(CancellationToken cancellationToken)
        {
            if (dnsListenService is null)
            {
                return Ok(new { reloaded = false });
            }

            try
            {
                await dnsListenService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false);
                return Ok(new { reloaded = true });
            }
            catch (Exception ex)
            {
                return BadRequest(new { error = ex.Message });
            }
        }

        private static bool IsProtectedAuthKey(string key) =>
            string.Equals(key, AuthService.PasswordHashSettingKey, StringComparison.Ordinal)
            || string.Equals(key, AuthService.SessionSecretSettingKey, StringComparison.Ordinal);
    }
}
