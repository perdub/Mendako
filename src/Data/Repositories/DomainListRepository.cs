using System.Text.Json;
using Mendako.DTOs;
using Mendako.Models;
using Mendako.Services;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Repositories
{
    public class DomainListRepository(AppContext context, DomainListStore store)
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public async Task<List<DomainList>> GetAllAsync(CancellationToken cancellationToken = default)
        {
            return await context.DomainLists
                .AsNoTracking()
                .OrderBy(l => l.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<DomainList> CreateAsync(UpsertDomainListRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);

            var normalizedName = NormalizeName(request.Name);
            var exists = await context.DomainLists
                .AnyAsync(l => l.Name.ToLower() == normalizedName.ToLower(), cancellationToken)
                .ConfigureAwait(false);

            if (exists)
            {
                throw new InvalidOperationException($"Domain list '{normalizedName}' already exists.");
            }

            var entity = new DomainList
            {
                Name = normalizedName,
                Description = request.Description?.Trim() ?? string.Empty,
                Enabled = request.Enabled,
                MatchSubdomains = request.MatchSubdomains,
                RefreshIntervalHours = Math.Clamp(request.RefreshIntervalHours, 1, 24),
                AutoRefreshEnabled = request.AutoRefreshEnabled,
                UpdatedAtUtc = DateTime.UtcNow,
            };

            var urls = NormalizeLines(request.Urls);
            var domains = NormalizeLines(request.Domains);
            var excludes = NormalizeLines(request.ExcludeDomains);
            var refIds = await ValidateReferencedListsAsync(entity.Id, request.ReferencedListIds, cancellationToken).ConfigureAwait(false);

            entity.UrlsJson = JsonSerializer.Serialize(urls, JsonOptions);
            entity.DomainsJson = JsonSerializer.Serialize(domains, JsonOptions);
            entity.ExcludeDomainsJson = JsonSerializer.Serialize(excludes, JsonOptions);
            entity.ReferencedListIdsJson = JsonSerializer.Serialize(refIds, JsonOptions);

            await context.DomainLists.AddAsync(entity, cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            await store.ReloadFromDbAsync(fetchExternalUrls: urls.Count > 0, onlyRefreshListId: entity.Id, cancellationToken).ConfigureAwait(false);
            return await context.DomainLists.AsNoTracking().FirstAsync(l => l.Id == entity.Id, cancellationToken).ConfigureAwait(false);
        }

        public async Task<DomainList> UpdateAsync(
            Guid id,
            UpsertDomainListRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);

            var entity = await context.DomainLists
                .FirstOrDefaultAsync(l => l.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Domain list '{id}' not found.");

            var normalizedName = NormalizeName(request.Name);
            var duplicate = await context.DomainLists
                .AnyAsync(l => l.Id != id && l.Name.ToLower() == normalizedName.ToLower(), cancellationToken)
                .ConfigureAwait(false);

            if (duplicate)
            {
                throw new InvalidOperationException($"Domain list '{normalizedName}' already exists.");
            }

            var oldUrls = DomainListStore.DeserializeStringList(entity.UrlsJson);
            var newUrls = NormalizeLines(request.Urls);
            var urlsChanged = !oldUrls.SequenceEqual(newUrls, StringComparer.OrdinalIgnoreCase);

            var domains = NormalizeLines(request.Domains);
            var excludes = NormalizeLines(request.ExcludeDomains);
            var refIds = await ValidateReferencedListsAsync(id, request.ReferencedListIds, cancellationToken).ConfigureAwait(false);

            entity.Name = normalizedName;
            entity.Description = request.Description?.Trim() ?? string.Empty;
            entity.Enabled = request.Enabled;
            entity.MatchSubdomains = request.MatchSubdomains;
            entity.RefreshIntervalHours = Math.Clamp(request.RefreshIntervalHours, 1, 24);
            entity.AutoRefreshEnabled = request.AutoRefreshEnabled;
            entity.UrlsJson = JsonSerializer.Serialize(newUrls, JsonOptions);
            entity.DomainsJson = JsonSerializer.Serialize(domains, JsonOptions);
            entity.ExcludeDomainsJson = JsonSerializer.Serialize(excludes, JsonOptions);
            entity.ReferencedListIdsJson = JsonSerializer.Serialize(refIds, JsonOptions);
            entity.UpdatedAtUtc = DateTime.UtcNow;

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            await store.ReloadFromDbAsync(
                fetchExternalUrls: urlsChanged && newUrls.Count > 0,
                onlyRefreshListId: id,
                cancellationToken).ConfigureAwait(false);

            return await context.DomainLists.AsNoTracking().FirstAsync(l => l.Id == id, cancellationToken).ConfigureAwait(false);
        }

        public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var entity = await context.DomainLists
                .FirstOrDefaultAsync(l => l.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Domain list '{id}' not found.");

            var others = await context.DomainLists
                .Where(l => l.Id != id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var other in others)
            {
                var refs = DomainListStore.DeserializeGuidList(other.ReferencedListIdsJson);
                if (refs.Contains(id))
                {
                    var filtered = refs.Where(r => r != id).ToList();
                    other.ReferencedListIdsJson = JsonSerializer.Serialize(filtered, JsonOptions);
                    other.UpdatedAtUtc = DateTime.UtcNow;
                }
            }

            context.DomainLists.Remove(entity);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await store.ReloadFromDbAsync(fetchExternalUrls: false, onlyRefreshListId: null, cancellationToken).ConfigureAwait(false);
        }

        private async Task<List<Guid>> ValidateReferencedListsAsync(
            Guid selfId,
            IReadOnlyList<Guid>? requestedIds,
            CancellationToken cancellationToken)
        {
            if (requestedIds is null || requestedIds.Count == 0)
            {
                return [];
            }

            var distinct = requestedIds.Where(id => id != Guid.Empty && id != selfId).Distinct().ToList();
            if (distinct.Count == 0)
            {
                if (requestedIds.Contains(selfId))
                {
                    throw new ArgumentException("A domain list cannot reference itself.");
                }

                return [];
            }

            if (requestedIds.Contains(selfId))
            {
                throw new ArgumentException("A domain list cannot reference itself.");
            }

            var allLists = await context.DomainLists
                .AsNoTracking()
                .ToDictionaryAsync(l => l.Id, l => DomainListStore.DeserializeGuidList(l.ReferencedListIdsJson), cancellationToken)
                .ConfigureAwait(false);

            foreach (var targetId in distinct)
            {
                if (!allLists.ContainsKey(targetId))
                {
                    throw new ArgumentException($"Referenced domain list '{targetId}' does not exist.");
                }

                if (CreatesCycle(selfId, targetId, allLists, []))
                {
                    throw new ArgumentException("Circular reference detected between domain lists.");
                }
            }

            return distinct;
        }

        private static bool CreatesCycle(
            Guid selfId,
            Guid currentId,
            Dictionary<Guid, IReadOnlyList<Guid>> graph,
            HashSet<Guid> visited)
        {
            if (currentId == selfId)
            {
                return true;
            }

            if (!visited.Add(currentId) || !graph.TryGetValue(currentId, out var children))
            {
                return false;
            }

            foreach (var childId in children)
            {
                if (CreatesCycle(selfId, childId, graph, visited))
                {
                    return true;
                }
            }

            return false;
        }

        private static string NormalizeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Domain list name is required.");
            }

            return name.Trim();
        }

        private static List<string> NormalizeLines(IReadOnlyList<string>? items)
        {
            if (items is null || items.Count == 0)
            {
                return [];
            }

            return items
                .Select(i => i?.Trim() ?? string.Empty)
                .Where(i => !string.IsNullOrWhiteSpace(i))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
