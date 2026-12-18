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

            List<string> urls;
            List<string> domains;
            List<string> excludes;
            IReadOnlyList<Guid>? requestedRefIds;
            string rawContent;

            if (request.RawContent is not null)
            {
                (urls, domains, excludes, requestedRefIds) = await ParseUnifiedContentAsync(
                    entity.Id,
                    request.RawContent,
                    request.ReferencedListIds,
                    cancellationToken).ConfigureAwait(false);
                rawContent = request.RawContent;
            }
            else
            {
                urls = NormalizeLines(request.Urls);
                domains = NormalizeLines(request.Domains);
                excludes = NormalizeLines(request.ExcludeDomains);
                requestedRefIds = request.ReferencedListIds;
                rawContent = await BuildUnifiedTextFromDbAsync(urls, domains, excludes, requestedRefIds, cancellationToken)
                    .ConfigureAwait(false);
            }

            var refIds = await ValidateReferencedListsAsync(entity.Id, requestedRefIds, cancellationToken).ConfigureAwait(false);

            entity.UrlsJson = JsonSerializer.Serialize(urls, JsonOptions);
            entity.DomainsJson = JsonSerializer.Serialize(domains, JsonOptions);
            entity.ExcludeDomainsJson = JsonSerializer.Serialize(excludes, JsonOptions);
            entity.ReferencedListIdsJson = JsonSerializer.Serialize(refIds, JsonOptions);
            entity.RawContent = rawContent;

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

            List<string> newUrls;
            List<string> domains;
            List<string> excludes;
            IReadOnlyList<Guid>? requestedRefIds;
            string rawContent;

            if (request.RawContent is not null)
            {
                (newUrls, domains, excludes, requestedRefIds) = await ParseUnifiedContentAsync(
                    id,
                    request.RawContent,
                    request.ReferencedListIds,
                    cancellationToken).ConfigureAwait(false);
                rawContent = request.RawContent;
            }
            else
            {
                newUrls = NormalizeLines(request.Urls);
                domains = NormalizeLines(request.Domains);
                excludes = NormalizeLines(request.ExcludeDomains);
                requestedRefIds = request.ReferencedListIds;
                rawContent = await BuildUnifiedTextFromDbAsync(newUrls, domains, excludes, requestedRefIds, cancellationToken)
                    .ConfigureAwait(false);
            }

            var urlsChanged = !oldUrls.SequenceEqual(newUrls, StringComparer.OrdinalIgnoreCase);
            var refIds = await ValidateReferencedListsAsync(id, requestedRefIds, cancellationToken).ConfigureAwait(false);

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
            entity.RawContent = rawContent;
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

        private async Task<(List<string> Urls, List<string> Domains, List<string> Excludes, List<Guid> RefIds)> ParseUnifiedContentAsync(
            Guid selfId,
            string rawContent,
            IReadOnlyList<Guid>? extraRefIds,
            CancellationToken cancellationToken)
        {
            var urls = new List<string>();
            var domains = new List<string>();
            var excludes = new List<string>();
            var refIds = new List<Guid>(extraRefIds ?? []);

            var allLists = await context.DomainLists
                .AsNoTracking()
                .Select(l => new { l.Id, l.Name })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var rawLine in rawContent.Split(["\r\n", "\n"], StringSplitOptions.None))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line)
                    || line.StartsWith('#')
                    || line.StartsWith("//", StringComparison.Ordinal)
                    || line.StartsWith(';')
                    || line.StartsWith('['))
                {
                    continue;
                }

                // Strip inline `# ...` comments (require whitespace before # on URLs and excluded URLs to keep fragments intact)
                var withoutBang = line.StartsWith('!') ? line[1..].TrimStart() : line;
                var isUrlCandidate = withoutBang.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || withoutBang.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || withoutBang.StartsWith("file://", StringComparison.OrdinalIgnoreCase);

                var commentIdx = isUrlCandidate
                    ? line.IndexOf(" #", StringComparison.Ordinal)
                    : line.IndexOf('#');
                if (commentIdx >= 0)
                {
                    line = line[..commentIdx].TrimEnd();
                    if (string.IsNullOrEmpty(line))
                    {
                        continue;
                    }
                }

                if (isUrlCandidate && !line.StartsWith('!'))
                {
                    urls.Add(line);
                }
                else if (line.StartsWith('@'))
                {
                    var refSpec = line.StartsWith("@list:", StringComparison.OrdinalIgnoreCase)
                        ? line[6..].Trim()
                        : line[1..].Trim();
                    if (string.IsNullOrEmpty(refSpec))
                    {
                        continue;
                    }

                    Guid? matchedId = Guid.TryParse(refSpec, out var parsedGuid)
                        ? parsedGuid
                        : allLists.FirstOrDefault(l => string.Equals(l.Name, refSpec, StringComparison.OrdinalIgnoreCase))?.Id;

                    if (!matchedId.HasValue || matchedId.Value == Guid.Empty)
                    {
                        throw new ArgumentException($"Referenced list '@{refSpec}' was not found.");
                    }

                    if (matchedId.Value == selfId)
                    {
                        throw new ArgumentException("A domain list cannot reference itself.");
                    }

                    refIds.Add(matchedId.Value);
                }
                else if (line.StartsWith('!'))
                {
                    var exc = line[1..].Trim();
                    if (!string.IsNullOrEmpty(exc))
                    {
                        excludes.Add(exc);
                    }
                }
                else
                {
                    domains.Add(line);
                }
            }

            return (
                NormalizeLines(urls),
                NormalizeLines(domains),
                NormalizeLines(excludes),
                refIds.Distinct().ToList());
        }

        private async Task<string> BuildUnifiedTextFromDbAsync(
            IReadOnlyList<string> urls,
            IReadOnlyList<string> domains,
            IReadOnlyList<string> excludes,
            IReadOnlyList<Guid>? refIds,
            CancellationToken cancellationToken)
        {
            var refNames = new List<string>();
            if (refIds is { Count: > 0 })
            {
                var idToName = await context.DomainLists
                    .AsNoTracking()
                    .ToDictionaryAsync(l => l.Id, l => l.Name, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var id in refIds)
                {
                    refNames.Add(idToName.TryGetValue(id, out var nm) ? nm : id.ToString());
                }
            }

            return BuildUnifiedText(urls, domains, excludes, refNames);
        }

        public static string BuildUnifiedText(
            IReadOnlyList<string> urls,
            IReadOnlyList<string> domains,
            IReadOnlyList<string> excludes,
            IReadOnlyList<string> referencedListNames)
        {
            var sections = new List<string>();

            if (referencedListNames.Count > 0)
            {
                sections.Add("# Included Lists\n" + string.Join('\n', referencedListNames.Select(n => $"@{n}")));
            }
            if (urls.Count > 0)
            {
                sections.Add("# External URLs\n" + string.Join('\n', urls));
            }
            if (domains.Count > 0)
            {
                sections.Add("# Rules\n" + string.Join('\n', domains));
            }
            if (excludes.Count > 0)
            {
                sections.Add("# Exceptions\n" + string.Join('\n', excludes.Select(e => e.StartsWith('!') ? e : $"!{e}")));
            }

            return string.Join("\n\n", sections);
        }
    }
}
