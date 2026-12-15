using System.Security.Cryptography;
using System.Text.Json;
using Mendako.DTOs;
using Mendako.Models;
using Mendako.Services;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Repositories
{
    public class DnsClientRepository(
        AppContext context,
        SettingsRepository settingsRepository,
        DnsClientStore? store = null)
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private static readonly HashSet<string> ReservedTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            "api",
            "dns-query",
            "health",
            "assets",
            "auth",
            ".well-known",
        };

        private static readonly char[] TokenAlphabet = "abcdefghijkmnopqrstuvwxyz23456789".ToCharArray();

        public async Task<List<DnsClientProfile>> GetAllAsync(CancellationToken cancellationToken = default)
        {
            return await context.DnsClients
                .AsNoTracking()
                .OrderBy(c => c.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<DnsClientProfile> CreateAsync(UpsertDnsClientRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            var normalizedName = NormalizeName(request.Name);

            var duplicate = await context.DnsClients
                .AnyAsync(c => c.Name.ToLower() == normalizedName.ToLower(), cancellationToken)
                .ConfigureAwait(false);
            if (duplicate)
            {
                throw new InvalidOperationException($"Client '{normalizedName}' already exists.");
            }

            var tokens = NormalizeTokens(request.Tokens);
            var domains = NormalizeDomains(request.Domains);
            var cidrs = NormalizeCidrs(request.AllowedCidrs);
            var tags = NormalizeTags(request.Tags);

            await EnsureUniqueIdentifiersAsync(null, tokens, domains, cancellationToken).ConfigureAwait(false);

            var entity = new DnsClientProfile
            {
                Name = normalizedName,
                Description = request.Description?.Trim() ?? string.Empty,
                Enabled = request.Enabled,
                AllowSniProxyAccess = request.AllowSniProxyAccess,
                TokensJson = JsonSerializer.Serialize(tokens, JsonOptions),
                DomainsJson = JsonSerializer.Serialize(domains, JsonOptions),
                AllowedCidrsJson = JsonSerializer.Serialize(cidrs, JsonOptions),
                TagsJson = JsonSerializer.Serialize(tags, JsonOptions),
                UpdatedAtUtc = DateTime.UtcNow,
            };

            await context.DnsClients.AddAsync(entity, cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (store is not null)
            {
                await store.ReloadFromDbAsync(cancellationToken).ConfigureAwait(false);
            }

            return entity;
        }

        public async Task<DnsClientProfile> UpdateAsync(
            Guid id,
            UpsertDnsClientRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            var entity = await context.DnsClients
                .FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Client '{id}' not found.");

            var normalizedName = NormalizeName(request.Name);
            var duplicate = await context.DnsClients
                .AnyAsync(c => c.Id != id && c.Name.ToLower() == normalizedName.ToLower(), cancellationToken)
                .ConfigureAwait(false);
            if (duplicate)
            {
                throw new InvalidOperationException($"Client '{normalizedName}' already exists.");
            }

            var tokens = NormalizeTokens(request.Tokens);
            var domains = NormalizeDomains(request.Domains);
            var cidrs = NormalizeCidrs(request.AllowedCidrs);
            var tags = NormalizeTags(request.Tags);

            await EnsureUniqueIdentifiersAsync(id, tokens, domains, cancellationToken).ConfigureAwait(false);

            entity.Name = normalizedName;
            entity.Description = request.Description?.Trim() ?? string.Empty;
            entity.Enabled = request.Enabled;
            entity.AllowSniProxyAccess = request.AllowSniProxyAccess;
            entity.TokensJson = JsonSerializer.Serialize(tokens, JsonOptions);
            entity.DomainsJson = JsonSerializer.Serialize(domains, JsonOptions);
            entity.AllowedCidrsJson = JsonSerializer.Serialize(cidrs, JsonOptions);
            entity.TagsJson = JsonSerializer.Serialize(tags, JsonOptions);
            entity.UpdatedAtUtc = DateTime.UtcNow;

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (store is not null)
            {
                await store.ReloadFromDbAsync(cancellationToken).ConfigureAwait(false);
            }

            return entity;
        }

        public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var entity = await context.DnsClients
                .FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Client '{id}' not found.");

            context.DnsClients.Remove(entity);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (store is not null)
            {
                await store.ReloadFromDbAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task<DnsClientSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default)
        {
            var raw = await settingsRepository.Read(DnsClientStore.BaseDomainsSettingKey).ConfigureAwait(false);
            var configured = DnsClientStore.DeserializeStringList(raw);
            return new DnsClientSettingsDto(configured);
        }

        public async Task<DnsClientSettingsDto> UpdateSettingsAsync(
            UpdateDnsClientSettingsRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            var normalized = NormalizeDomains(request.BaseDomains);
            var serialized = JsonSerializer.Serialize(normalized, JsonOptions);
            await settingsRepository.Write(DnsClientStore.BaseDomainsSettingKey, serialized).ConfigureAwait(false);

            if (store is not null)
            {
                await store.ReloadFromDbAsync(cancellationToken).ConfigureAwait(false);
            }

            return new DnsClientSettingsDto(normalized);
        }

        public static string GenerateRandomToken(int length = 12)
        {
            var chars = new char[Math.Clamp(length, 6, 32)];
            for (var i = 0; i < chars.Length; i++)
            {
                chars[i] = TokenAlphabet[RandomNumberGenerator.GetInt32(TokenAlphabet.Length)];
            }

            return new string(chars);
        }

        private async Task EnsureUniqueIdentifiersAsync(
            Guid? excludeClientId,
            IReadOnlyList<string> tokens,
            IReadOnlyList<string> domains,
            CancellationToken cancellationToken)
        {
            if (tokens.Count == 0 && domains.Count == 0)
            {
                return;
            }

            var otherClients = await context.DnsClients
                .AsNoTracking()
                .Where(c => !excludeClientId.HasValue || c.Id != excludeClientId.Value)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var tokenSet = new HashSet<string>(tokens, StringComparer.OrdinalIgnoreCase);
            var domainSet = new HashSet<string>(domains, StringComparer.OrdinalIgnoreCase);

            foreach (var other in otherClients)
            {
                foreach (var otherToken in DnsClientStore.DeserializeStringList(other.TokensJson))
                {
                    if (tokenSet.Contains(otherToken))
                    {
                        throw new InvalidOperationException(
                            $"Token/alias '{otherToken}' is already assigned to client '{other.Name}'.");
                    }
                }

                foreach (var otherDomain in DnsClientStore.DeserializeStringList(other.DomainsJson))
                {
                    if (domainSet.Contains(otherDomain))
                    {
                        throw new InvalidOperationException(
                            $"Domain '{otherDomain}' is already assigned to client '{other.Name}'.");
                    }
                }
            }
        }

        private static string NormalizeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Client name is required.", nameof(name));
            }

            return name.Trim();
        }

        private static List<string> NormalizeTokens(IReadOnlyList<string>? rawTokens)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in rawTokens ?? [])
            {
                var token = item?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(token))
                {
                    continue;
                }

                if (ReservedTokens.Contains(token))
                {
                    throw new ArgumentException($"Token/alias '{token}' is reserved.", nameof(rawTokens));
                }

                if (token.Length > 63 || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                {
                    throw new ArgumentException(
                        $"Token/alias '{token}' must contain only ASCII letters, digits, '-' or '_' (max 63 chars).",
                        nameof(rawTokens));
                }

                if (seen.Add(token))
                {
                    result.Add(token);
                }
            }

            return result;
        }

        private static List<string> NormalizeDomains(IReadOnlyList<string>? rawDomains)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in rawDomains ?? [])
            {
                var domain = DnsClientStore.NormalizeHost(item);
                if (string.IsNullOrEmpty(domain))
                {
                    continue;
                }

                if (domain.Any(char.IsWhiteSpace) || !domain.Contains('.', StringComparison.Ordinal))
                {
                    throw new ArgumentException($"Invalid domain '{item}'.", nameof(rawDomains));
                }

                if (seen.Add(domain))
                {
                    result.Add(domain);
                }
            }

            return result;
        }

        private static List<string> NormalizeCidrs(IReadOnlyList<string>? rawCidrs)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in rawCidrs ?? [])
            {
                var trimmed = item?.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    continue;
                }

                if (!DnsClientStore.TryParseNetwork(trimmed, out var network))
                {
                    throw new ArgumentException($"Invalid IP or CIDR '{item}'.", nameof(rawCidrs));
                }

                var canonical = $"{network.BaseAddress}/{network.PrefixLength}";
                if (seen.Add(canonical))
                {
                    result.Add(canonical);
                }
            }

            return result;
        }

        private static List<string> NormalizeTags(IReadOnlyList<string>? rawTags)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in rawTags ?? [])
            {
                var tag = item?.Trim();
                if (!string.IsNullOrEmpty(tag) && seen.Add(tag))
                {
                    result.Add(tag);
                }
            }

            return result;
        }
    }
}
