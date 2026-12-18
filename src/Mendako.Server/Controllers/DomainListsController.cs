using Mendako.DTOs;
using Mendako.Models;
using Mendako.Repositories;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/domain-lists")]
    public class DomainListsController(
        DomainListRepository repository,
        DomainListStore store) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<IReadOnlyList<DomainListDto>>> GetAll(CancellationToken cancellationToken)
        {
            var items = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            var idToName = items.ToDictionary(l => l.Id, l => l.Name);
            return Ok(items.Select(e => ToDto(e, idToName)).ToList());
        }

        [HttpPost]
        public async Task<ActionResult<DomainListDto>> Create(
            [FromBody] UpsertDomainListRequest request,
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
        public async Task<ActionResult<DomainListDto>> Update(
            Guid listId,
            [FromBody] UpsertDomainListRequest request,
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
        public async Task<ActionResult<DomainListDto>> Refresh(Guid listId, CancellationToken cancellationToken)
        {
            var items = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            if (items.All(l => l.Id != listId))
            {
                return NotFound(new ApiErrorDto($"Domain list '{listId}' not found."));
            }

            await store.ReloadFromDbAsync(fetchExternalUrls: true, onlyRefreshListId: listId, cancellationToken).ConfigureAwait(false);
            var itemsList = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            var idToName = itemsList.ToDictionary(l => l.Id, l => l.Name);
            var updated = itemsList.First(l => l.Id == listId);
            return Ok(ToDto(updated, idToName));
        }

        [HttpPost("refresh-all")]
        public async Task<ActionResult<IReadOnlyList<DomainListDto>>> RefreshAll(CancellationToken cancellationToken)
        {
            await store.ReloadFromDbAsync(fetchExternalUrls: true, onlyRefreshListId: null, cancellationToken).ConfigureAwait(false);
            var items = await repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
            var idToName = items.ToDictionary(l => l.Id, l => l.Name);
            return Ok(items.Select(e => ToDto(e, idToName)).ToList());
        }

        [HttpGet("{listId:guid}/test")]
        public ActionResult<DomainListTestResultDto> TestDomain(
            Guid listId,
            [FromQuery] string domain)
        {
            if (string.IsNullOrWhiteSpace(domain))
            {
                return BadRequest(new ApiErrorDto("Domain query parameter is required."));
            }

            var normalized = domain.Trim().TrimEnd('.');
            var matched = store.IsMatch(listId.ToString(), normalized);
            return Ok(new DomainListTestResultDto(normalized, matched));
        }

        private DomainListDto ToDto(DomainList entity, Dictionary<Guid, string> idToName)
        {
            var hasStats = store.TryGetRuntimeStats(
                entity.Id,
                out var count,
                out var lastRefreshedAtUtc,
                out var lastError);

            var urls = DomainListStore.DeserializeStringList(entity.UrlsJson);
            var domains = DomainListStore.DeserializeStringList(entity.DomainsJson);
            var excludes = DomainListStore.DeserializeStringList(entity.ExcludeDomainsJson);
            var refs = DomainListStore.DeserializeGuidList(entity.ReferencedListIdsJson);
            var rawContent = !string.IsNullOrEmpty(entity.RawContent)
                ? entity.RawContent
                : DomainListRepository.BuildUnifiedText(
                    urls,
                    domains,
                    excludes,
                    refs.Select(id => idToName.TryGetValue(id, out var n) ? n : id.ToString()).ToList());

            return new DomainListDto(
                entity.Id,
                entity.Name,
                entity.Description,
                entity.Enabled,
                entity.MatchSubdomains,
                entity.RefreshIntervalHours,
                entity.AutoRefreshEnabled,
                urls,
                domains,
                excludes,
                refs,
                hasStats ? count : entity.LastDomainCount,
                hasStats ? lastRefreshedAtUtc : entity.LastRefreshedAtUtc,
                hasStats ? lastError : entity.LastError,
                entity.UpdatedAtUtc,
                rawContent);
        }
    }
}
