using Mendako.DTOs;
using Mendako.Models;
using Mendako.Repositories;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/ip-lists")]
    public class IpListsController(
        IpListRepository repository,
        IpListStore store) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<IReadOnlyList<IpListDto>>> GetAll(CancellationToken cancellationToken)
        {
            var items = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            var idToName = items.ToDictionary(l => l.Id, l => l.Name);
            return Ok(items.Select(e => ToDto(e, idToName)).ToList());
        }

        [HttpPost]
        public async Task<ActionResult<IpListDto>> Create(
            [FromBody] UpsertIpListRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var created = await repository.CreateAsync(request, cancellationToken).ConfigureAwait(false);
                var items = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
                var idToName = items.ToDictionary(l => l.Id, l => l.Name);
                return Ok(ToDto(created, idToName));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPut("{listId:guid}")]
        public async Task<ActionResult<IpListDto>> Update(
            Guid listId,
            [FromBody] UpsertIpListRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var updated = await repository.UpdateAsync(listId, request, cancellationToken).ConfigureAwait(false);
                var items = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
                var idToName = items.ToDictionary(l => l.Id, l => l.Name);
                return Ok(ToDto(updated, idToName));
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

        [HttpDelete("{listId:guid}")]
        public async Task<ActionResult> Delete(Guid listId, CancellationToken cancellationToken)
        {
            try
            {
                await repository.DeleteAsync(listId, cancellationToken).ConfigureAwait(false);
                return NoContent();
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPost("{listId:guid}/refresh")]
        public async Task<ActionResult<IpListDto>> Refresh(Guid listId, CancellationToken cancellationToken)
        {
            var items = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            if (items.All(l => l.Id != listId))
            {
                return NotFound(new ApiErrorDto($"IP list '{listId}' not found."));
            }

            await store.ReloadFromDbAsync(fetchExternalUrls: true, onlyRefreshListId: listId, cancellationToken).ConfigureAwait(false);
            var updatedItems = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            var idToName = updatedItems.ToDictionary(l => l.Id, l => l.Name);
            return Ok(ToDto(updatedItems.First(l => l.Id == listId), idToName));
        }

        [HttpPost("refresh-all")]
        public async Task<ActionResult<IReadOnlyList<IpListDto>>> RefreshAll(CancellationToken cancellationToken)
        {
            await store.ReloadFromDbAsync(fetchExternalUrls: true, onlyRefreshListId: null, cancellationToken).ConfigureAwait(false);
            var items = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            var idToName = items.ToDictionary(l => l.Id, l => l.Name);
            return Ok(items.Select(e => ToDto(e, idToName)).ToList());
        }

        [HttpGet("{listId:guid}/test")]
        public ActionResult<IpListTestResultDto> TestIp(
            Guid listId,
            [FromQuery] string ip)
        {
            if (string.IsNullOrWhiteSpace(ip))
            {
                return BadRequest(new ApiErrorDto("IP query parameter is required."));
            }

            var trimmed = ip.Trim();
            var matched = store.IsMatch(listId.ToString(), trimmed);
            return Ok(new IpListTestResultDto(trimmed, matched));
        }

        private IpListDto ToDto(IpList entity, Dictionary<Guid, string> idToName)
        {
            store.TryGetRuntimeStats(entity.Id, out var runtimeRangeCount);
            var urls = IpListStore.DeserializeStringList(entity.UrlsJson);
            var entries = IpListStore.DeserializeStringList(entity.EntriesJson);
            var excludes = IpListStore.DeserializeStringList(entity.ExcludeEntriesJson);
            var refs = IpListStore.DeserializeGuidList(entity.ReferencedListIdsJson);
            var refNames = refs
                .Select(id => idToName.TryGetValue(id, out var name) ? name : id.ToString())
                .ToList();

            return new IpListDto(
                entity.Id,
                entity.Name,
                entity.Description,
                entity.Enabled,
                entity.RefreshIntervalHours,
                entity.AutoRefreshEnabled,
                urls,
                entries,
                excludes,
                refs,
                refNames,
                entity.RawContent,
                entity.LastEntryCount,
                runtimeRangeCount,
                entity.LastRefreshedAtUtc,
                entity.LastError,
                entity.UpdatedAtUtc);
        }
    }
}
