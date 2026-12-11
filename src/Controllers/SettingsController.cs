using Mendako.DTOs;
using Mendako.Repositories;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/settings")]
    public class SettingsController(SettingsRepository settingsRepository) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<IReadOnlyList<SettingDto>>> GetAll(CancellationToken cancellationToken)
        {
            var items = await settingsRepository.ReadAll(cancellationToken).ConfigureAwait(false);
            var result = items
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

            await settingsRepository.Write(key, request.Value ?? string.Empty).ConfigureAwait(false);
            var updated = await settingsRepository.ReadEntry(key, cancellationToken).ConfigureAwait(false);

            return Ok(new SettingDto(key, updated?.Value ?? request.Value, updated?.UpdatedAtUtc));
        }
    }
}
