using Mendako.Models;

namespace Mendako.DTOs
{
    public sealed record DnsRecordDto(
        Guid Id,
        Guid DnsZoneId,
        string Name,
        DnsRecordKind Type,
        string Value,
        int Ttl,
        ushort Priority,
        ushort Weight,
        ushort Port,
        bool Enabled,
        bool IsSystemManaged);

    public sealed record DnsZoneDto(
        Guid Id,
        string Name,
        string PrimaryNs,
        string AdminEmail,
        uint Serial,
        int Refresh,
        int Retry,
        int Expire,
        int MinimumTtl,
        bool Enabled,
        IReadOnlyList<DnsRecordDto> Records);

    public sealed record UpsertDnsZoneRequest(
        string Name,
        string? PrimaryNs,
        string? AdminEmail,
        uint? Serial,
        int? Refresh,
        int? Retry,
        int? Expire,
        int? MinimumTtl,
        bool Enabled = true);

    public sealed record UpsertDnsRecordRequest(
        string Name,
        DnsRecordKind Type,
        string Value,
        int Ttl = 60,
        ushort Priority = 0,
        ushort Weight = 0,
        ushort Port = 0,
        bool Enabled = true);
}
