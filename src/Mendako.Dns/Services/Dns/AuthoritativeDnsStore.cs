using System.Net.Sockets;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Models;
using Mendako.Utils;
using Microsoft.EntityFrameworkCore;
using IPAddress = System.Net.IPAddress;

namespace Mendako.Services
{
    public sealed class AuthoritativeDnsStore(
        IServiceProvider serviceProvider,
        NetworkInterfaceMonitorService networkMonitor,
        ILogger<AuthoritativeDnsStore> logger)
    {
        private CompiledZone[] _zones = [];

        public IReadOnlyList<string> LoadedZoneNames => Volatile.Read(ref _zones).Select(z => z.ZoneName).ToList();

        public async Task ReloadAsync(CancellationToken cancellationToken = default)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppContext>();
            var zones = await db.DnsZones
                .AsNoTracking()
                .Where(z => z.Enabled)
                .Include(z => z.Records.Where(r => r.Enabled))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            UpdateFromZones(zones);
        }

        public void UpdateFromZones(IEnumerable<DnsZone> zones)
        {
            var compiled = zones
                .Where(z => z.Enabled && !string.IsNullOrWhiteSpace(z.Name))
                .Select(CompileZone)
                .OrderByDescending(z => z.ZoneName.Length)
                .ToArray();

            Interlocked.Exchange(ref _zones, compiled);
            logger.LogDebug("Authoritative DNS store updated with {ZoneCount} zone(s).", compiled.Length);
        }

        public bool TryResolve(DnsContext dnsContext, out DnsMessage? response)
        {
            response = null;
            var question = dnsContext.Request?.Questions.FirstOrDefault();
            if (question is null)
            {
                return false;
            }

            var normalizedDomain = dnsContext.NormalizedDomain;
            if (string.IsNullOrEmpty(normalizedDomain))
            {
                return false;
            }

            var zones = Volatile.Read(ref _zones);
            var zone = FindLongestMatchingZone(zones, normalizedDomain, out var relativeName);
            if (zone is null)
            {
                return false;
            }

            var qName = question.Name;
            var qType = question.RecordType;
            var msg = dnsContext.CreateResponse(ReturnCode.NoError);
            msg.IsAuthoritiveAnswer = true;

            if (TryFindMatchingOwnerRecords(zone, relativeName, out var ownerRecords))
            {
                var emitted = EmitRecordsForQuestion(zones, zone, qName, relativeName, qType, ownerRecords, msg.AnswerRecords);
                if (!emitted && relativeName == "@")
                {
                    emitted = TryEmitSynthesizedApexRecords(zone, qName, qType, msg.AnswerRecords);
                }

                if (!emitted)
                {
                    // NODATA (RFC 2308)
                    msg.AuthorityRecords.Add(BuildSoaRecord(zone, relativeName == "@" ? qName : null));
                }

                response = msg;
                return true;
            }

            // Apex SOA/NS even if no explicit rows exist for "@"
            if (relativeName == "@" && TryEmitSynthesizedApexRecords(zone, qName, qType, msg.AnswerRecords))
            {
                response = msg;
                return true;
            }

            if (relativeName == "@")
            {
                // Zone apex exists even with zero records -> NODATA
                msg.AuthorityRecords.Add(BuildSoaRecord(zone, qName));
                response = msg;
                return true;
            }

            // Dynamic IP reflection records:
            //   1.2.3.4.address.<zone>      -> A 1.2.3.4
            //   1-2-3-4.address.<zone>      -> A 1.2.3.4
            //   2001-db8--1.address.<zone>  -> AAAA 2001:db8::1
            if (TryParseAddressSubdomain(relativeName, out var embeddedIp))
            {
                var ttl = Math.Max(60, zone.MinimumTtl > 0 ? zone.MinimumTtl : 300);
                var isV4 = embeddedIp.AddressFamily == AddressFamily.InterNetwork;
                if (isV4 && (qType == RecordType.A || qType == RecordType.Any))
                {
                    msg.AnswerRecords.Add(new ARecord(qName, ttl, embeddedIp));
                }
                else if (!isV4 && (qType == RecordType.Aaaa || qType == RecordType.Any))
                {
                    msg.AnswerRecords.Add(new AaaaRecord(qName, ttl, embeddedIp));
                }
                else
                {
                    // NODATA (RFC 2308) for mismatched family/type
                    msg.AuthorityRecords.Add(BuildSoaRecord(zone));
                }

                response = msg;
                return true;
            }

            // Check if relativeName is an empty non-terminal (subdomain exists below it, e.g. a.b.zone exists and query is b.zone)
            var prefixDot = $".{relativeName}";
            if (zone.RecordsByOwner.Keys.Any(k => k.EndsWith(prefixDot, StringComparison.Ordinal)))
            {
                msg.AuthorityRecords.Add(BuildSoaRecord(zone));
                response = msg;
                return true;
            }

            // NXDOMAIN (RFC 2308)
            msg.ReturnCode = ReturnCode.NxDomain;
            msg.AuthorityRecords.Add(BuildSoaRecord(zone));
            response = msg;
            return true;
        }

        private bool EmitRecordsForQuestion(
            CompiledZone[] allZones,
            CompiledZone currentZone,
            DomainName qName,
            string relativeName,
            RecordType qType,
            List<DnsRecord> ownerRecords,
            List<DnsRecordBase> answers)
        {
            var matchedDirect = false;
            DnsRecord? cnameRecord = null;

            foreach (var rec in ownerRecords)
            {
                if (rec.Type == DnsRecordKind.CName)
                {
                    cnameRecord ??= rec;
                }

                if (qType == RecordType.Any || MatchesKind(rec.Type, qType))
                {
                    AddMaterializedRecords(qName, rec, answers);
                    matchedDirect = true;
                }
            }

            if (matchedDirect)
            {
                if (qType == RecordType.Any && relativeName == "@")
                {
                    _ = TryEmitSynthesizedApexRecords(currentZone, qName, RecordType.Soa, answers);
                }
                return true;
            }

            if (cnameRecord is not null && qType != RecordType.CName)
            {
                AddMaterializedRecords(qName, cnameRecord, answers);
                FollowIntraZoneCName(allZones, cnameRecord.Value, qType, answers, depth: 0);
                return true;
            }

            return false;
        }

        private void FollowIntraZoneCName(
            CompiledZone[] allZones,
            string targetFqdn,
            RecordType qType,
            List<DnsRecordBase> answers,
            int depth)
        {
            if (depth >= 5 || string.IsNullOrWhiteSpace(targetFqdn))
            {
                return;
            }

            var normalizedTarget = targetFqdn.Trim().TrimEnd('.').ToLowerInvariant();
            var targetZone = FindLongestMatchingZone(allZones, normalizedTarget, out var targetRelative);
            if (targetZone is null || !TryFindMatchingOwnerRecords(targetZone, targetRelative, out var targetRecords))
            {
                return;
            }

            var targetName = DomainName.Parse(normalizedTarget);
            DnsRecord? nextCname = null;
            var added = false;

            foreach (var rec in targetRecords)
            {
                if (rec.Type == DnsRecordKind.CName)
                {
                    nextCname ??= rec;
                }

                if (MatchesKind(rec.Type, qType))
                {
                    AddMaterializedRecords(targetName, rec, answers);
                    added = true;
                }
            }

            if (!added && nextCname is not null)
            {
                AddMaterializedRecords(targetName, nextCname, answers);
                FollowIntraZoneCName(allZones, nextCname.Value, qType, answers, depth + 1);
            }
        }

        private void AddMaterializedRecords(DomainName qName, DnsRecord rec, List<DnsRecordBase> answers)
        {
            var ttl = Math.Max(0, rec.Ttl);

            switch (rec.Type)
            {
                case DnsRecordKind.A when IPAddress.TryParse(rec.Value, out var ip4) && ip4.AddressFamily == AddressFamily.InterNetwork:
                    answers.Add(new ARecord(qName, ttl, ip4));
                    break;

                case DnsRecordKind.Aaaa when IPAddress.TryParse(rec.Value, out var ip6) && ip6.AddressFamily == AddressFamily.InterNetworkV6:
                    answers.Add(new AaaaRecord(qName, ttl, ip6));
                    break;

                case DnsRecordKind.CName when !string.IsNullOrWhiteSpace(rec.Value):
                    answers.Add(new CNameRecord(qName, ttl, DomainName.Parse(rec.Value.Trim())));
                    break;

                case DnsRecordKind.Txt:
                    answers.Add(DnsRecordHelper.CreateTxtRecord(qName, ttl, rec.Value, allowMultiQuoted: true));
                    break;

                case DnsRecordKind.Mx when !string.IsNullOrWhiteSpace(rec.Value):
                    answers.Add(new MxRecord(qName, ttl, rec.Priority, DomainName.Parse(rec.Value.Trim())));
                    break;

                case DnsRecordKind.Ns when !string.IsNullOrWhiteSpace(rec.Value):
                    answers.Add(new NsRecord(qName, ttl, DomainName.Parse(rec.Value.Trim())));
                    break;

                case DnsRecordKind.Ptr when !string.IsNullOrWhiteSpace(rec.Value):
                    answers.Add(new PtrRecord(qName, ttl, DomainName.Parse(rec.Value.Trim())));
                    break;

                case DnsRecordKind.Srv when !string.IsNullOrWhiteSpace(rec.Value):
                    answers.Add(new SrvRecord(qName, ttl, rec.Priority, rec.Weight, rec.Port, DomainName.Parse(rec.Value.Trim())));
                    break;

                case DnsRecordKind.Caa:
                {
                    var parts = rec.Value.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2)
                    {
                        answers.Add(new CAARecord(qName, ttl, (byte)Math.Clamp((int)rec.Priority, 0, 255), parts[0], parts[1].Trim('"')));
                    }
                    break;
                }

                case DnsRecordKind.InterfaceA:
                    foreach (var ip in ResolveInterfaceIps(rec.Value, AddressFamily.InterNetwork))
                    {
                        answers.Add(new ARecord(qName, ttl, ip));
                    }
                    break;

                case DnsRecordKind.InterfaceAAAA:
                    foreach (var ip in ResolveInterfaceIps(rec.Value, AddressFamily.InterNetworkV6))
                    {
                        answers.Add(new AaaaRecord(qName, ttl, ip));
                    }
                    break;

                case DnsRecordKind.Svcb:
                    answers.Add(BuildSvcBRecord(qName, ttl, rec));
                    break;
            }
        }

        private static SvcBRecord BuildSvcBRecord(DomainName qName, int ttl, DnsRecord rec)
        {
            // Value format: "<target> [alpn=dot,h2] [port=853] [ipv4hint=1.2.3.4] [ipv6hint=::1] [no-default-alpn]"
            var tokens = (rec.Value ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var targetStr = tokens.Length > 0 && !tokens[0].Contains('=', StringComparison.Ordinal) ? tokens[0] : ".";
            var target = string.Equals(targetStr, ".", StringComparison.Ordinal) ? DomainName.Root : DomainName.Parse(targetStr);
            var paramStart = tokens.Length > 0 && !tokens[0].Contains('=', StringComparison.Ordinal) ? 1 : 0;

            var parameters = new Dictionary<ServiceBindingParameterKey, ServiceBindingParameterBase>();
            if (rec.Port > 0)
            {
                parameters[ServiceBindingParameterKey.Port] = new PortServiceBindingParameter(rec.Port);
            }

            if (rec.Priority > 0)
            {
                for (var i = paramStart; i < tokens.Length; i++)
                {
                    var tok = tokens[i];
                    if (string.Equals(tok, "no-default-alpn", StringComparison.OrdinalIgnoreCase))
                    {
                        parameters[ServiceBindingParameterKey.NoDefaultALPN] = new NoDefaultALPNServiceBindingParameter();
                        continue;
                    }

                    var eqIdx = tok.IndexOf('=');
                    if (eqIdx <= 0 || eqIdx >= tok.Length - 1)
                    {
                        continue;
                    }

                    var key = tok[..eqIdx].Trim();
                    var val = tok[(eqIdx + 1)..].Trim().Trim('"');

                    if (string.Equals(key, "alpn", StringComparison.OrdinalIgnoreCase))
                    {
                        using var ms = new MemoryStream();
                        foreach (var proto in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var bytes = System.Text.Encoding.ASCII.GetBytes(proto);
                            if (bytes.Length is > 0 and <= byte.MaxValue)
                            {
                                ms.WriteByte((byte)bytes.Length);
                                ms.Write(bytes, 0, bytes.Length);
                            }
                        }

                        if (ms.Length > 0)
                        {
                            parameters[ServiceBindingParameterKey.ALPN] =
                                new UnknownServiceBindingParameter(ServiceBindingParameterKey.ALPN, ms.ToArray());
                        }
                    }
                    else if (string.Equals(key, "port", StringComparison.OrdinalIgnoreCase) && ushort.TryParse(val, out var port))
                    {
                        parameters[ServiceBindingParameterKey.Port] = new PortServiceBindingParameter(port);
                    }
                    else if (string.Equals(key, "ipv4hint", StringComparison.OrdinalIgnoreCase))
                    {
                        using var ms = new MemoryStream();
                        foreach (var rawIp in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            if (IPAddress.TryParse(rawIp, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                            {
                                ms.Write(ip.GetAddressBytes());
                            }
                        }

                        if (ms.Length > 0)
                        {
                            parameters[ServiceBindingParameterKey.IPv4Hint] =
                                new UnknownServiceBindingParameter(ServiceBindingParameterKey.IPv4Hint, ms.ToArray());
                        }
                    }
                    else if (string.Equals(key, "ipv6hint", StringComparison.OrdinalIgnoreCase))
                    {
                        using var ms = new MemoryStream();
                        foreach (var rawIp in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            if (IPAddress.TryParse(rawIp, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
                            {
                                ms.Write(ip.GetAddressBytes());
                            }
                        }

                        if (ms.Length > 0)
                        {
                            parameters[ServiceBindingParameterKey.IPv6Hint] =
                                new UnknownServiceBindingParameter(ServiceBindingParameterKey.IPv6Hint, ms.ToArray());
                        }
                    }
                }
            }

            return new SvcBRecord(qName, ttl, rec.Priority, target, parameters);
        }

        private IReadOnlyList<IPAddress> ResolveInterfaceIps(string selector, AddressFamily family)
        {
            var interfaces = networkMonitor.CurrentInterfaces;
            if (interfaces.Count == 0)
            {
                interfaces = networkMonitor.ScanAndLogInterfaces();
            }

            var mode = selector?.Trim() ?? string.Empty;
            var publicOnly = string.Equals(mode, "public", StringComparison.OrdinalIgnoreCase);
            var autoPrimary = string.IsNullOrEmpty(mode)
                || string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode, "primary", StringComparison.OrdinalIgnoreCase)
                || publicOnly;

            var classified = interfaces.Select(NetworkAddressClassifier.ClassifyInterface);
            var filtered = autoPrimary
                ? classified.Where(i => string.Equals(i.Category, "primary", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(i.Status, "Up", StringComparison.OrdinalIgnoreCase))
                : classified.Where(i => string.Equals(i.Name, mode, StringComparison.OrdinalIgnoreCase));

            var ips = new List<IPAddress>();
            foreach (var iface in filtered)
            {
                foreach (var addr in iface.Addresses)
                {
                    if (string.Equals(addr.Scope, "loopback", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(addr.Scope, "link-local", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (publicOnly && !string.Equals(addr.Scope, "public", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (IPAddress.TryParse(addr.Address, out var ip) && ip.AddressFamily == family)
                    {
                        ips.Add(ip);
                    }
                }
            }

            return ips.Distinct().ToList();
        }

        private static bool TryEmitSynthesizedApexRecords(
            CompiledZone zone,
            DomainName qName,
            RecordType qType,
            List<DnsRecordBase> answers)
        {
            if (qType == RecordType.Soa)
            {
                answers.Add(BuildSoaRecord(zone, qName));
                return true;
            }

            if (qType == RecordType.Ns)
            {
                var nsName = string.IsNullOrWhiteSpace(zone.PrimaryNs)
                    ? $"ns1.{zone.ZoneName}"
                    : zone.PrimaryNs;
                answers.Add(new NsRecord(qName, Math.Max(60, zone.MinimumTtl), DomainName.Parse(nsName)));
                return true;
            }

            return false;
        }

        private static SoaRecord BuildSoaRecord(CompiledZone zone, DomainName? overrideName = null)
        {
            var zoneDomain = overrideName ?? DomainName.Parse(zone.ZoneName);
            var ns = DomainName.Parse(string.IsNullOrWhiteSpace(zone.PrimaryNs) ? $"ns1.{zone.ZoneName}" : zone.PrimaryNs);
            var email = DomainName.Parse(string.IsNullOrWhiteSpace(zone.AdminEmail) ? $"hostmaster.{zone.ZoneName}" : zone.AdminEmail);

            return new SoaRecord(
                zoneDomain,
                Math.Max(60, zone.MinimumTtl),
                ns,
                email,
                zone.Serial,
                zone.Refresh,
                zone.Retry,
                zone.Expire,
                zone.MinimumTtl);
        }

        private static bool TryFindMatchingOwnerRecords(
            CompiledZone zone,
            string relativeName,
            out List<DnsRecord> records)
        {
            if (zone.RecordsByOwner.TryGetValue(relativeName, out records!))
            {
                return true;
            }

            if (relativeName == "@")
            {
                records = [];
                return false;
            }

            // RFC 4592 wildcard lookup: strip leftmost labels and test "*.<rest>", then "*"
            var current = relativeName;
            while (true)
            {
                var dotIdx = current.IndexOf('.');
                if (dotIdx < 0)
                {
                    break;
                }

                current = current[(dotIdx + 1)..];
                if (zone.RecordsByOwner.TryGetValue($"*.{current}", out records!))
                {
                    return true;
                }
            }

            if (zone.RecordsByOwner.TryGetValue("*", out records!))
            {
                return true;
            }

            records = [];
            return false;
        }

        private static CompiledZone? FindLongestMatchingZone(
            CompiledZone[] zones,
            string normalizedDomain,
            out string relativeName)
        {
            foreach (var zone in zones)
            {
                if (string.Equals(normalizedDomain, zone.ZoneName, StringComparison.Ordinal))
                {
                    relativeName = "@";
                    return zone;
                }

                if (normalizedDomain.Length > zone.ZoneName.Length + 1
                    && normalizedDomain.EndsWith(zone.ZoneName, StringComparison.Ordinal)
                    && normalizedDomain[normalizedDomain.Length - zone.ZoneName.Length - 1] == '.')
                {
                    relativeName = normalizedDomain[..(normalizedDomain.Length - zone.ZoneName.Length - 1)];
                    return zone;
                }
            }

            relativeName = string.Empty;
            return null;
        }

        private static bool MatchesKind(DnsRecordKind kind, RecordType qType)
        {
            return kind switch
            {
                DnsRecordKind.A or DnsRecordKind.InterfaceA => qType == RecordType.A,
                DnsRecordKind.Aaaa or DnsRecordKind.InterfaceAAAA => qType == RecordType.Aaaa,
                DnsRecordKind.Svcb => qType == RecordType.SvcB,
                DnsRecordKind.CName => qType == RecordType.CName,
                DnsRecordKind.Txt => qType == RecordType.Txt,
                DnsRecordKind.Mx => qType == RecordType.Mx,
                DnsRecordKind.Ns => qType == RecordType.Ns,
                DnsRecordKind.Ptr => qType == RecordType.Ptr,
                DnsRecordKind.Srv => qType == RecordType.Srv,
                DnsRecordKind.Caa => qType == RecordType.CAA,
                _ => false,
            };
        }

        private static CompiledZone CompileZone(DnsZone zone)
        {
            var zoneName = zone.Name.Trim().TrimEnd('.').ToLowerInvariant();
            var byOwner = new Dictionary<string, List<DnsRecord>>(StringComparer.Ordinal);

            foreach (var rec in zone.Records.Where(r => r.Enabled))
            {
                var rel = NormalizeRelativeName(rec.Name, zoneName);
                if (!byOwner.TryGetValue(rel, out var list))
                {
                    list = [];
                    byOwner[rel] = list;
                }

                list.Add(rec);
            }

            return new CompiledZone(
                zoneName,
                zone.PrimaryNs.Trim().TrimEnd('.').ToLowerInvariant(),
                NormalizeRName(zone.AdminEmail, zoneName),
                zone.Serial,
                zone.Refresh,
                zone.Retry,
                zone.Expire,
                zone.MinimumTtl,
                byOwner);
        }

        internal static bool TryParseAddressSubdomain(string relativeName, out IPAddress address)
        {
            address = IPAddress.None;
            if (string.IsNullOrWhiteSpace(relativeName))
            {
                return false;
            }

            const string marker = ".address";
            if (!relativeName.EndsWith(marker, StringComparison.Ordinal))
            {
                return false;
            }

            var before = relativeName[..^marker.Length];
            if (string.IsNullOrEmpty(before))
            {
                return false;
            }

            // 1. Direct dotted IPv4 (e.g. "1.2.3.4" or "app.1.2.3.4")
            if (TryParseTrailingDottedIpv4(before, out address))
            {
                return true;
            }

            // 2. Last label dashed IPv4 (e.g. "1-2-3-4") or dashed IPv6 (e.g. "2001-db8--1")
            var lastDot = before.LastIndexOf('.');
            var candidate = lastDot >= 0 ? before[(lastDot + 1)..] : before;
            if (string.IsNullOrEmpty(candidate) || !candidate.Contains('-'))
            {
                return false;
            }

            // Try dashed IPv4: exactly 4 numeric octets separated by '-'
            var v4Parts = candidate.Split('-');
            if (v4Parts.Length == 4
                && byte.TryParse(v4Parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var o1)
                && byte.TryParse(v4Parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var o2)
                && byte.TryParse(v4Parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var o3)
                && byte.TryParse(v4Parts[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var o4))
            {
                address = new IPAddress([o1, o2, o3, o4]);
                return true;
            }

            // Try dashed IPv6: replace '-' with ':' (so "--" naturally becomes "::")
            var v6Candidate = candidate.Replace('-', ':');
            if (IPAddress.TryParse(v6Candidate, out var ip6) && ip6.AddressFamily == AddressFamily.InterNetworkV6)
            {
                address = ip6;
                return true;
            }

            return false;
        }

        private static bool TryParseTrailingDottedIpv4(string before, out IPAddress address)
        {
            address = IPAddress.None;
            var labels = before.Split('.');
            if (labels.Length < 4)
            {
                return false;
            }

            var candidate = $"{labels[^4]}.{labels[^3]}.{labels[^2]}.{labels[^1]}";
            if (IPAddress.TryParse(candidate, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
            {
                address = parsed;
                return true;
            }

            return false;
        }

        internal static string NormalizeRelativeName(string rawName, string zoneName)
        {
            var n = rawName.Trim().TrimEnd('.').ToLowerInvariant();
            if (string.IsNullOrEmpty(n) || n == "@" || string.Equals(n, zoneName, StringComparison.Ordinal))
            {
                return "@";
            }

            var suffix = $".{zoneName}";
            if (n.EndsWith(suffix, StringComparison.Ordinal))
            {
                n = n[..^suffix.Length];
            }

            return string.IsNullOrEmpty(n) ? "@" : n;
        }

        private static string NormalizeRName(string emailOrRName, string zoneName)
        {
            if (string.IsNullOrWhiteSpace(emailOrRName))
            {
                return $"hostmaster.{zoneName}";
            }

            var trimmed = emailOrRName.Trim().TrimEnd('.');
            var atIdx = trimmed.IndexOf('@');
            if (atIdx > 0)
            {
                var local = trimmed[..atIdx].Replace(".", "\\.", StringComparison.Ordinal);
                return $"{local}.{trimmed[(atIdx + 1)..]}";
            }

            return trimmed;
        }

        private sealed record CompiledZone(
            string ZoneName,
            string PrimaryNs,
            string AdminEmail,
            uint Serial,
            int Refresh,
            int Retry,
            int Expire,
            int MinimumTtl,
            Dictionary<string, List<DnsRecord>> RecordsByOwner);
    }
}
