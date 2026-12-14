using Mendako.DTOs;
using Mendako.Models;
using Mendako.Repositories;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/dns-zones")]
    public class DnsZonesController(DnsZoneRepository repository) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<IReadOnlyList<DnsZoneDto>>> GetAll(CancellationToken cancellationToken)
        {
            var zones = await repository.GetAllZonesAsync(cancellationToken).ConfigureAwait(false);
            return Ok(zones.Select(ToDto).ToList());
        }

        [HttpPost]
        public async Task<ActionResult<DnsZoneDto>> CreateZone(
            [FromBody] UpsertDnsZoneRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var created = await repository.CreateZoneAsync(request, cancellationToken).ConfigureAwait(false);
                return Ok(ToDto(created));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPut("{zoneId:guid}")]
        public async Task<ActionResult<DnsZoneDto>> UpdateZone(
            Guid zoneId,
            [FromBody] UpsertDnsZoneRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var updated = await repository.UpdateZoneAsync(zoneId, request, cancellationToken).ConfigureAwait(false);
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

        [HttpDelete("{zoneId:guid}")]
        public async Task<ActionResult> DeleteZone(Guid zoneId, CancellationToken cancellationToken)
        {
            try
            {
                await repository.DeleteZoneAsync(zoneId, cancellationToken).ConfigureAwait(false);
                return NoContent();
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPost("{zoneId:guid}/records")]
        public async Task<ActionResult<DnsRecordDto>> AddRecord(
            Guid zoneId,
            [FromBody] UpsertDnsRecordRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var created = await repository.AddRecordAsync(zoneId, request, cancellationToken).ConfigureAwait(false);
                return Ok(ToRecordDto(created));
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

        [HttpPut("{zoneId:guid}/records/{recordId:guid}")]
        public async Task<ActionResult<DnsRecordDto>> UpdateRecord(
            Guid zoneId,
            Guid recordId,
            [FromBody] UpsertDnsRecordRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var updated = await repository.UpdateRecordAsync(zoneId, recordId, request, cancellationToken).ConfigureAwait(false);
                return Ok(ToRecordDto(updated));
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

        [HttpDelete("{zoneId:guid}/records/{recordId:guid}")]
        public async Task<ActionResult> DeleteRecord(
            Guid zoneId,
            Guid recordId,
            CancellationToken cancellationToken)
        {
            try
            {
                await repository.DeleteRecordAsync(zoneId, recordId, cancellationToken).ConfigureAwait(false);
                return NoContent();
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
        }

        private static DnsZoneDto ToDto(DnsZone zone) => new(
            zone.Id,
            zone.Name,
            zone.PrimaryNs,
            zone.AdminEmail,
            zone.Serial,
            zone.Refresh,
            zone.Retry,
            zone.Expire,
            zone.MinimumTtl,
            zone.Enabled,
            zone.Records.Select(ToRecordDto).ToList());

        private static DnsRecordDto ToRecordDto(DnsRecord r) => new(
            r.Id,
            r.DnsZoneId,
            r.Name,
            r.Type,
            r.Value,
            r.Ttl,
            r.Priority,
            r.Weight,
            r.Port,
            r.Enabled,
            r.IsSystemManaged);
    }
}
