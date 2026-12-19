using System.Text.Json;
using Mendako.Dns.Filtering;
using Mendako.DTOs;
using Mendako.Models;
using Mendako.Services;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Repositories
{
    public class IpListRepository(AppContext context, IpListStore store)
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public async Task<List<IpList>> GetAllAsync(CancellationToken cancellationToken = default)
        {
            return await context.IpLists
                .AsNoTracking()
                .OrderBy(l => l.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<IpList> CreateAsync(UpsertIpListRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);

            var normalizedName = NormalizeName(request.Name);
            var exists = await context.IpLists
                .AnyAsync(l => l.Name.ToLower() == normalizedName.ToLower(), cancellationToken)
                .ConfigureAwait(false);

            if (exists)
            {
                throw new InvalidOperationException($"IP list '{normalizedName}' already exists.");
            }

            var entity = new IpList
            {
                Name = normalizedName,
                Description = request.Description?.Trim() ?? string.Empty,
                Enabled = request.Enabled,
                RefreshIntervalHours = Math.Clamp(request.RefreshIntervalHours, 1, 24),
                AutoRefreshEnabled = request.AutoRefreshEnabled,
                UpdatedAtUtc = DateTime.UtcNow,
            };

            var (urls, entries, excludes, refIds, rawContent) = await ParseRequestAsync(entity.Id, request, cancellationToken).ConfigureAwait(false);
            var validatedRefs = await ValidateReferencedListsAsync(entity.Id, refIds, cancellationToken).ConfigureAwait(false);

            entity.UrlsJson = JsonSerializer.Serialize(urls, JsonOptions);
            entity.EntriesJson = JsonSerializer.Serialize(entries, JsonOptions);
            entity.ExcludeEntriesJson = JsonSerializer.Serialize(excludes, JsonOptions);
            entity.ReferencedListIdsJson = JsonSerializer.Serialize(validatedRefs, JsonOptions);
            entity.RawContent = rawContent;

            await context.IpLists.AddAsync(entity, cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            await store.ReloadFromDbAsync(fetchExternalUrls: urls.Count > 0, onlyRefreshListId: entity.Id, cancellationToken).ConfigureAwait(false);
            return await context.IpLists.AsNoTracking().FirstAsync(l => l.Id == entity.Id, cancellationToken).ConfigureAwait(false);
        }

        public async Task<IpList> UpdateAsync(Guid id, UpsertIpListRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);

            var entity = await context.IpLists
                .FirstOrDefaultAsync(l => l.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"IP list '{id}' not found.");

            var normalizedName = NormalizeName(request.Name);
            var duplicate = await context.IpLists
                .AnyAsync(l => l.Id != id && l.Name.ToLower() == normalizedName.ToLower(), cancellationToken)
                .ConfigureAwait(false);

            if (duplicate)
            {
                throw new InvalidOperationException($"IP list '{normalizedName}' already exists.");
            }

            var oldUrls = IpListStore.DeserializeStringList(entity.UrlsJson);
            var (urls, entries, excludes, refIds, rawContent) = await ParseRequestAsync(id, request, cancellationToken).ConfigureAwait(false);
            var validatedRefs = await ValidateReferencedListsAsync(id, refIds, cancellationToken).ConfigureAwait(false);

            entity.Name = normalizedName;
            entity.Description = request.Description?.Trim() ?? string.Empty;
            entity.Enabled = request.Enabled;
            entity.RefreshIntervalHours = Math.Clamp(request.RefreshIntervalHours, 1, 24);
            entity.AutoRefreshEnabled = request.AutoRefreshEnabled;
            entity.UrlsJson = JsonSerializer.Serialize(urls, JsonOptions);
            entity.EntriesJson = JsonSerializer.Serialize(entries, JsonOptions);
            entity.ExcludeEntriesJson = JsonSerializer.Serialize(excludes, JsonOptions);
            entity.ReferencedListIdsJson = JsonSerializer.Serialize(validatedRefs, JsonOptions);
            entity.RawContent = rawContent;
            entity.UpdatedAtUtc = DateTime.UtcNow;

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var urlsChanged = !oldUrls.SequenceEqual(urls, StringComparer.OrdinalIgnoreCase);
            await store.ReloadFromDbAsync(fetchExternalUrls: urlsChanged, onlyRefreshListId: id, cancellationToken).ConfigureAwait(false);
            return await context.IpLists.AsNoTracking().FirstAsync(l => l.Id == id, cancellationToken).ConfigureAwait(false);
        }

        public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var entity = await context.IpLists
                .FirstOrDefaultAsync(l => l.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"IP list '{id}' not found.");

            context.IpLists.Remove(entity);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await store.ReloadFromDbAsync(fetchExternalUrls: false, onlyRefreshListId: null, cancellationToken).ConfigureAwait(false);
        }

        private async Task<(List<string> Urls, List<string> Entries, List<string> Excludes, List<Guid> RefIds, string RawContent)> ParseRequestAsync(
            Guid selfId,
            UpsertIpListRequest request,
            CancellationToken cancellationToken)
        {
            if (request.RawContent is not null)
            {
                var allLists = await context.IpLists
                    .AsNoTracking()
                    .Select(l => new { l.Id, l.Name })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var nameToId = allLists.ToDictionary(l => l.Name, l => l.Id, StringComparer.OrdinalIgnoreCase);

                var urls = new List<string>();
                var entries = new List<string>();
                var excludes = new List<string>();
                var refs = new List<Guid>();

                if (request.ReferencedListIds is not null)
                {
                    refs.AddRange(request.ReferencedListIds);
                }

                foreach (var rawLine in IpListStore.SplitRawLines(request.RawContent))
                {
                    var line = IpListStore.StripComment(rawLine).Trim();
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    if (line.StartsWith('!'))
                    {
                        var target = line[1..].Trim();
                        if (target.StartsWith('@') || IpListStore.IsHttpUrl(target))
                        {
                            // Handled directly by IpListStore from RawContent
                            continue;
                        }

                        if (!IpRangeSet.IsValidEntry(target))
                        {
                            throw new ArgumentException($"Invalid excluded IP/CIDR/range entry: '{target}'.");
                        }

                        excludes.Add(target);
                        continue;
                    }

                    if (line.StartsWith('@'))
                    {
                        var refName = line[1..].Trim();
                        if (refName.StartsWith("list:", StringComparison.OrdinalIgnoreCase))
                        {
                            refName = refName[5..].Trim();
                        }

                        if (!nameToId.TryGetValue(refName, out var refId))
                        {
                            throw new ArgumentException($"Referenced IP list '{refName}' not found.");
                        }

                        if (refId == selfId)
                        {
                            throw new ArgumentException("An IP list cannot reference itself.");
                        }

                        refs.Add(refId);
                        continue;
                    }

                    if (IpListStore.IsHttpUrl(line))
                    {
                        urls.Add(line);
                        continue;
                    }

                    if (!IpRangeSet.IsValidEntry(line))
                    {
                        throw new ArgumentException($"Invalid IP/CIDR/range entry: '{line}'.");
                    }

                    entries.Add(line);
                }

                return (
                    urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    entries.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    excludes.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    refs.Distinct().ToList(),
                    request.RawContent);
            }

            var normUrls = NormalizeLines(request.Urls);
            var normEntries = NormalizeLines(request.Entries);
            var normExcludes = NormalizeLines(request.ExcludeEntries);
            var normRefs = request.ReferencedListIds?.Distinct().ToList() ?? [];

            var lines = new List<string>();
            lines.AddRange(normUrls);
            lines.AddRange(normEntries);
            foreach (var e in normExcludes)
            {
                lines.Add($"!{e}");
            }

            return (normUrls, normEntries, normExcludes, normRefs, string.Join('\n', lines));
        }

        private async Task<List<Guid>> ValidateReferencedListsAsync(
            Guid selfId,
            IReadOnlyList<Guid> requestedIds,
            CancellationToken cancellationToken)
        {
            if (requestedIds.Count == 0)
            {
                return [];
            }

            var existingIds = await context.IpLists
                .AsNoTracking()
                .Select(l => l.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var validSet = existingIds.ToHashSet();

            return requestedIds
                .Where(id => id != selfId && validSet.Contains(id))
                .Distinct()
                .ToList();
        }

        private static string NormalizeName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("IP list name is required.");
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
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
