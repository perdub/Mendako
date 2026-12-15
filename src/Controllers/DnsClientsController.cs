using Mendako.DTOs;
using Mendako.Models;
using Mendako.Repositories;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/clients")]
    public class DnsClientsController(
        DnsClientRepository repository,
        DnsClientStore store) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<IReadOnlyList<DnsClientDto>>> GetAll(CancellationToken cancellationToken)
        {
            var clients = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            return Ok(clients.Select(ToDto).ToList());
        }

        [HttpPost]
        public async Task<ActionResult<DnsClientDto>> Create(
            [FromBody] UpsertDnsClientRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var created = await repository.CreateAsync(request, cancellationToken).ConfigureAwait(false);
                return Ok(ToDto(created));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPut("{clientId:guid}")]
        public async Task<ActionResult<DnsClientDto>> Update(
            Guid clientId,
            [FromBody] UpsertDnsClientRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var updated = await repository.UpdateAsync(clientId, request, cancellationToken).ConfigureAwait(false);
                return Ok(ToDto(updated));
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpDelete("{clientId:guid}")]
        public async Task<ActionResult> Delete(Guid clientId, CancellationToken cancellationToken)
        {
            try
            {
                await repository.DeleteAsync(clientId, cancellationToken).ConfigureAwait(false);
                return NoContent();
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPost("generate-token")]
        public ActionResult<GeneratedClientTokenDto> GenerateToken()
        {
            return Ok(new GeneratedClientTokenDto(DnsClientRepository.GenerateRandomToken()));
        }

        [HttpGet("settings")]
        public async Task<ActionResult<DnsClientSettingsDto>> GetSettings(CancellationToken cancellationToken)
        {
            var settings = await repository.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            var effectiveBaseDomains = store.GetBaseDomains();
            if (settings.BaseDomains.Count == 0 && effectiveBaseDomains.Count > 0)
            {
                return Ok(new DnsClientSettingsDto(effectiveBaseDomains));
            }

            return Ok(settings);
        }

        [HttpPut("settings")]
        public async Task<ActionResult<DnsClientSettingsDto>> UpdateSettings(
            [FromBody] UpdateDnsClientSettingsRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var updated = await repository.UpdateSettingsAsync(request, cancellationToken).ConfigureAwait(false);
                return Ok(updated);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        private DnsClientDto ToDto(DnsClientProfile entity)
        {
            store.TryGetRuntimeStats(
                entity.Id,
                out var lastSeenUtc,
                out var lastSeenIp,
                out var lastMatchedBy,
                out var queriesCount);

            return new DnsClientDto(
                entity.Id,
                entity.Name,
                entity.Description,
                entity.Enabled,
                entity.AllowSniProxyAccess,
                DnsClientStore.DeserializeStringList(entity.TokensJson),
                DnsClientStore.DeserializeStringList(entity.DomainsJson),
                DnsClientStore.DeserializeStringList(entity.AllowedCidrsJson),
                DnsClientStore.DeserializeStringList(entity.TagsJson),
                entity.UpdatedAtUtc,
                lastSeenUtc,
                lastSeenIp,
                lastMatchedBy,
                queriesCount);
        }
    }
}
