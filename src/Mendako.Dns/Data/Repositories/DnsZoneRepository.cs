using Mendako.DTOs;
using Mendako.Models;
using Mendako.Services;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Repositories
{
    public class DnsZoneRepository(AppContext context, AuthoritativeDnsStore store)
    {
        public async Task<IReadOnlyList<DnsZone>> GetAllZonesAsync(CancellationToken cancellationToken = default)
        {
            return await context.DnsZones
                .AsNoTracking()
                .Include(z => z.Records.OrderBy(r => r.Name).ThenBy(r => r.Type))
                .OrderBy(z => z.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<DnsZone?> GetZoneAsync(Guid zoneId, CancellationToken cancellationToken = default)
        {
            return await context.DnsZones
                .Include(z => z.Records)
                .FirstOrDefaultAsync(z => z.Id == zoneId, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<DnsZone> CreateZoneAsync(UpsertDnsZoneRequest request, CancellationToken cancellationToken = default)
        {
            var normalizedName = NormalizeZoneName(request.Name);
            if (string.IsNullOrEmpty(normalizedName))
            {
                throw new ArgumentException("Zone name cannot be empty.", nameof(request));
            }

            var exists = await context.DnsZones.AnyAsync(z => z.Name == normalizedName, cancellationToken).ConfigureAwait(false);
            if (exists)
            {
                throw new InvalidOperationException($"DNS zone '{normalizedName}' already exists.");
            }

            var zone = new DnsZone
            {
                Name = normalizedName,
                PrimaryNs = string.IsNullOrWhiteSpace(request.PrimaryNs) ? $"ns1.{normalizedName}" : request.PrimaryNs.Trim().TrimEnd('.').ToLowerInvariant(),
                AdminEmail = string.IsNullOrWhiteSpace(request.AdminEmail) ? $"hostmaster.{normalizedName}" : request.AdminEmail.Trim().TrimEnd('.').ToLowerInvariant(),
                Serial = request.Serial ?? GenerateInitialSerial(),
                Refresh = Math.Max(60, request.Refresh ?? 3600),
                Retry = Math.Max(30, request.Retry ?? 600),
                Expire = Math.Max(300, request.Expire ?? 604800),
                MinimumTtl = Math.Max(10, request.MinimumTtl ?? 60),
                Enabled = request.Enabled,
                UpdatedAtUtc = DateTime.UtcNow,
            };

            await context.DnsZones.AddAsync(zone, cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await store.ReloadAsync(cancellationToken).ConfigureAwait(false);
            return zone;
        }

        public async Task<DnsZone> UpdateZoneAsync(Guid zoneId, UpsertDnsZoneRequest request, CancellationToken cancellationToken = default)
        {
            var zone = await context.DnsZones
                .Include(z => z.Records)
                .FirstOrDefaultAsync(z => z.Id == zoneId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"DNS zone '{zoneId}' was not found.");

            var normalizedName = NormalizeZoneName(request.Name);
            if (string.IsNullOrEmpty(normalizedName))
            {
                throw new ArgumentException("Zone name cannot be empty.", nameof(request));
            }

            if (!string.Equals(zone.Name, normalizedName, StringComparison.Ordinal))
            {
                var conflict = await context.DnsZones.AnyAsync(z => z.Name == normalizedName && z.Id != zoneId, cancellationToken).ConfigureAwait(false);
                if (conflict)
                {
                    throw new InvalidOperationException($"DNS zone '{normalizedName}' already exists.");
                }
            }

            zone.Name = normalizedName;
            zone.PrimaryNs = string.IsNullOrWhiteSpace(request.PrimaryNs) ? $"ns1.{normalizedName}" : request.PrimaryNs.Trim().TrimEnd('.').ToLowerInvariant();
            zone.AdminEmail = string.IsNullOrWhiteSpace(request.AdminEmail) ? $"hostmaster.{normalizedName}" : request.AdminEmail.Trim().TrimEnd('.').ToLowerInvariant();
            zone.Serial = request.Serial ?? BumpSerial(zone.Serial);
            zone.Refresh = Math.Max(60, request.Refresh ?? zone.Refresh);
            zone.Retry = Math.Max(30, request.Retry ?? zone.Retry);
            zone.Expire = Math.Max(300, request.Expire ?? zone.Expire);
            zone.MinimumTtl = Math.Max(10, request.MinimumTtl ?? zone.MinimumTtl);
            zone.Enabled = request.Enabled;
            zone.UpdatedAtUtc = DateTime.UtcNow;

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await store.ReloadAsync(cancellationToken).ConfigureAwait(false);
            return zone;
        }

        public async Task DeleteZoneAsync(Guid zoneId, CancellationToken cancellationToken = default)
        {
            var zone = await context.DnsZones.FirstOrDefaultAsync(z => z.Id == zoneId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"DNS zone '{zoneId}' was not found.");

            context.DnsZones.Remove(zone);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await store.ReloadAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<DnsRecord> AddRecordAsync(Guid zoneId, UpsertDnsRecordRequest request, CancellationToken cancellationToken = default)
        {
            var zone = await context.DnsZones.FirstOrDefaultAsync(z => z.Id == zoneId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"DNS zone '{zoneId}' was not found.");

            var record = new DnsRecord
            {
                DnsZoneId = zone.Id,
                Name = AuthoritativeDnsStore.NormalizeRelativeName(request.Name, zone.Name),
                Type = request.Type,
                Value = (request.Value ?? string.Empty).Trim(),
                Ttl = Math.Max(0, request.Ttl),
                Priority = request.Priority,
                Weight = request.Weight,
                Port = request.Port,
                Enabled = request.Enabled,
                IsSystemManaged = false,
                UpdatedAtUtc = DateTime.UtcNow,
            };

            zone.Serial = BumpSerial(zone.Serial);
            zone.UpdatedAtUtc = DateTime.UtcNow;

            await context.DnsRecords.AddAsync(record, cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await store.ReloadAsync(cancellationToken).ConfigureAwait(false);
            return record;
        }

        public async Task<DnsRecord> UpdateRecordAsync(Guid zoneId, Guid recordId, UpsertDnsRecordRequest request, CancellationToken cancellationToken = default)
        {
            var zone = await context.DnsZones.FirstOrDefaultAsync(z => z.Id == zoneId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"DNS zone '{zoneId}' was not found.");

            var record = await context.DnsRecords
                .FirstOrDefaultAsync(r => r.Id == recordId && r.DnsZoneId == zoneId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"DNS record '{recordId}' was not found in zone '{zone.Name}'.");

            record.Name = AuthoritativeDnsStore.NormalizeRelativeName(request.Name, zone.Name);
            record.Type = request.Type;
            record.Value = (request.Value ?? string.Empty).Trim();
            record.Ttl = Math.Max(0, request.Ttl);
            record.Priority = request.Priority;
            record.Weight = request.Weight;
            record.Port = request.Port;
            record.Enabled = request.Enabled;
            record.UpdatedAtUtc = DateTime.UtcNow;

            zone.Serial = BumpSerial(zone.Serial);
            zone.UpdatedAtUtc = DateTime.UtcNow;

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await store.ReloadAsync(cancellationToken).ConfigureAwait(false);
            return record;
        }

        public async Task DeleteRecordAsync(Guid zoneId, Guid recordId, CancellationToken cancellationToken = default)
        {
            var zone = await context.DnsZones.FirstOrDefaultAsync(z => z.Id == zoneId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"DNS zone '{zoneId}' was not found.");

            var record = await context.DnsRecords
                .FirstOrDefaultAsync(r => r.Id == recordId && r.DnsZoneId == zoneId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"DNS record '{recordId}' was not found in zone '{zone.Name}'.");

            context.DnsRecords.Remove(record);
            zone.Serial = BumpSerial(zone.Serial);
            zone.UpdatedAtUtc = DateTime.UtcNow;

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await store.ReloadAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Inserts a temporary <c>_acme-challenge</c> TXT record in the matching authoritative zone and reloads the in-memory store.
        /// </summary>
        public async Task<Guid> AddAcmeChallengeTxtAsync(
            string identifierDomain,
            string txtDigest,
            int ttl = 60,
            CancellationToken cancellationToken = default)
        {
            var cleanDomain = identifierDomain.Trim().TrimEnd('.').ToLowerInvariant();
            if (cleanDomain.StartsWith("*.", StringComparison.Ordinal))
            {
                cleanDomain = cleanDomain[2..];
            }

            var challengeFqdn = $"_acme-challenge.{cleanDomain}";
            var zones = await context.DnsZones
                .Where(z => z.Enabled)
                .OrderByDescending(z => z.Name.Length)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var matchedZone = zones.FirstOrDefault(z =>
                string.Equals(cleanDomain, z.Name, StringComparison.Ordinal)
                || cleanDomain.EndsWith($".{z.Name}", StringComparison.Ordinal))
                ?? throw new InvalidOperationException(
                    $"No enabled authoritative DNS zone matches '{cleanDomain}' for DNS-01 challenge.");

            var relName = AuthoritativeDnsStore.NormalizeRelativeName(challengeFqdn, matchedZone.Name);
            var record = new DnsRecord
            {
                DnsZoneId = matchedZone.Id,
                Name = relName,
                Type = DnsRecordKind.Txt,
                Value = txtDigest,
                Ttl = Math.Max(1, ttl),
                Enabled = true,
                IsSystemManaged = true,
                UpdatedAtUtc = DateTime.UtcNow,
            };

            matchedZone.Serial = BumpSerial(matchedZone.Serial);
            matchedZone.UpdatedAtUtc = DateTime.UtcNow;

            await context.DnsRecords.AddAsync(record, cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await store.ReloadAsync(cancellationToken).ConfigureAwait(false);

            return record.Id;
        }

        public async Task RemoveAcmeChallengeTxtAsync(Guid recordId, CancellationToken cancellationToken = default)
        {
            var record = await context.DnsRecords
                .FirstOrDefaultAsync(r => r.Id == recordId, cancellationToken)
                .ConfigureAwait(false);

            if (record is null)
            {
                return;
            }

            var zone = await context.DnsZones.FirstOrDefaultAsync(z => z.Id == record.DnsZoneId, cancellationToken).ConfigureAwait(false);
            context.DnsRecords.Remove(record);
            if (zone is not null)
            {
                zone.Serial = BumpSerial(zone.Serial);
                zone.UpdatedAtUtc = DateTime.UtcNow;
            }

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await store.ReloadAsync(cancellationToken).ConfigureAwait(false);
        }

        private static string NormalizeZoneName(string name)
        {
            return (name ?? string.Empty).Trim().Trim('.').ToLowerInvariant();
        }

        private static uint GenerateInitialSerial()
        {
            var today = uint.Parse(DateTime.UtcNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);
            return (today * 100) + 1;
        }

        private static uint BumpSerial(uint current)
        {
            var todayBase = GenerateInitialSerial();
            return current >= todayBase ? current + 1 : todayBase;
        }
    }
}
