using System.Globalization;
using System.Net.Sockets;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using IPAddress = System.Net.IPAddress;

namespace Mendako.Dns
{
    public static class DnsRecordHelper
    {
        public static IReadOnlyList<DnsRecordBase> BuildRecordsFromSpec(
            DomainName recordName,
            string rawSpec,
            int defaultTtl,
            Func<RecordType, IEnumerable<IPAddress>>? interfaceIpResolver = null)
        {
            if (string.IsNullOrWhiteSpace(rawSpec))
            {
                return [];
            }

            var line = rawSpec.Trim();
            var ttl = Math.Max(0, defaultTtl);

            // Bare IP shorthand (e.g., "1.2.3.4" or "::1")
            if (IPAddress.TryParse(line, out var bareIp))
            {
                return bareIp.AddressFamily == AddressFamily.InterNetworkV6
                    ? [new AaaaRecord(recordName, ttl, bareIp)]
                    : [new ARecord(recordName, ttl, bareIp)];
            }

            var tokens = Tokenize(line);
            if (tokens.Count == 0)
            {
                return [];
            }

            var kind = tokens[0].ToUpperInvariant();
            switch (kind)
            {
                case "INTERFACE_A":
                {
                    if (tokens.Count >= 2 && int.TryParse(tokens[1], CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        ttl = Math.Max(0, parsedTtl);
                    }

                    var ips = interfaceIpResolver?.Invoke(RecordType.A) ?? [];
                    return ips.Where(ip => ip.AddressFamily == AddressFamily.InterNetwork)
                        .Select(ip => (DnsRecordBase)new ARecord(recordName, ttl, ip))
                        .ToList();
                }

                case "INTERFACE_AAAA":
                {
                    if (tokens.Count >= 2 && int.TryParse(tokens[1], CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        ttl = Math.Max(0, parsedTtl);
                    }

                    var ips = interfaceIpResolver?.Invoke(RecordType.Aaaa) ?? [];
                    return ips.Where(ip => ip.AddressFamily == AddressFamily.InterNetworkV6)
                        .Select(ip => (DnsRecordBase)new AaaaRecord(recordName, ttl, ip))
                        .ToList();
                }

                case "A" when tokens.Count >= 2 && IPAddress.TryParse(tokens[1], out var ip4) && ip4.AddressFamily == AddressFamily.InterNetwork:
                {
                    if (tokens.Count >= 3 && int.TryParse(tokens[2], CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        ttl = Math.Max(0, parsedTtl);
                    }

                    return [new ARecord(recordName, ttl, ip4)];
                }

                case "AAAA" when tokens.Count >= 2 && IPAddress.TryParse(tokens[1], out var ip6) && ip6.AddressFamily == AddressFamily.InterNetworkV6:
                {
                    if (tokens.Count >= 3 && int.TryParse(tokens[2], CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        ttl = Math.Max(0, parsedTtl);
                    }

                    return [new AaaaRecord(recordName, ttl, ip6)];
                }

                case "CNAME" when tokens.Count >= 2:
                {
                    if (tokens.Count >= 3 && int.TryParse(tokens[2], CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        ttl = Math.Max(0, parsedTtl);
                    }

                    return [new CNameRecord(recordName, ttl, DomainName.Parse(tokens[1]))];
                }

                case "NS" when tokens.Count >= 2:
                {
                    if (tokens.Count >= 3 && int.TryParse(tokens[2], CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        ttl = Math.Max(0, parsedTtl);
                    }

                    return [new NsRecord(recordName, ttl, DomainName.Parse(tokens[1]))];
                }

                case "PTR" when tokens.Count >= 2:
                {
                    if (tokens.Count >= 3 && int.TryParse(tokens[2], CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        ttl = Math.Max(0, parsedTtl);
                    }

                    return [new PtrRecord(recordName, ttl, DomainName.Parse(tokens[1]))];
                }

                case "TXT" when tokens.Count >= 2:
                {
                    if (tokens.Count >= 3 && int.TryParse(tokens[^1], CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        ttl = Math.Max(0, parsedTtl);
                        var text = tokens.Count == 3 ? tokens[1] : string.Join(' ', tokens.Skip(1).Take(tokens.Count - 2));
                        return [new TxtRecord(recordName, ttl, text)];
                    }

                    var fullText = tokens.Count == 2 ? tokens[1] : string.Join(' ', tokens.Skip(1));
                    return [new TxtRecord(recordName, ttl, fullText)];
                }

                case "MX" when tokens.Count >= 3 && ushort.TryParse(tokens[1], CultureInfo.InvariantCulture, out var pref):
                {
                    if (tokens.Count >= 4 && int.TryParse(tokens[3], CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        ttl = Math.Max(0, parsedTtl);
                    }

                    return [new MxRecord(recordName, ttl, pref, DomainName.Parse(tokens[2]))];
                }

                case "SRV" when tokens.Count >= 5
                    && ushort.TryParse(tokens[1], CultureInfo.InvariantCulture, out var priority)
                    && ushort.TryParse(tokens[2], CultureInfo.InvariantCulture, out var weight)
                    && ushort.TryParse(tokens[3], CultureInfo.InvariantCulture, out var port):
                {
                    if (tokens.Count >= 6 && int.TryParse(tokens[5], CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        ttl = Math.Max(0, parsedTtl);
                    }

                    return [new SrvRecord(recordName, ttl, priority, weight, port, DomainName.Parse(tokens[4]))];
                }

                case "CAA" when tokens.Count >= 4 && byte.TryParse(tokens[1], CultureInfo.InvariantCulture, out var flags):
                {
                    if (tokens.Count >= 5 && int.TryParse(tokens[4], CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        ttl = Math.Max(0, parsedTtl);
                    }

                    return [new CAARecord(recordName, ttl, flags, tokens[2], tokens[3])];
                }

                default:
                    return [];
            }
        }

        public static DnsRecordBase CloneRecord(DnsRecordBase record, int newTtl, DomainName? overrideName = null)
        {
            var name = overrideName ?? record.Name;
            var ttl = Math.Max(0, newTtl);

            return record switch
            {
                ARecord a => new ARecord(name, ttl, a.Address),
                AaaaRecord aaaa => new AaaaRecord(name, ttl, aaaa.Address),
                CNameRecord cname => new CNameRecord(name, ttl, cname.CanonicalName),
                TxtRecord txt => new TxtRecord(name, ttl, txt.TextParts),
                MxRecord mx => new MxRecord(name, ttl, mx.Preference, mx.ExchangeDomainName),
                NsRecord ns => new NsRecord(name, ttl, ns.NameServer),
                PtrRecord ptr => new PtrRecord(name, ttl, ptr.PointerDomainName),
                SoaRecord soa => new SoaRecord(
                    name,
                    ttl,
                    soa.MasterName,
                    soa.ResponsibleName,
                    soa.SerialNumber,
                    soa.RefreshInterval,
                    soa.RetryInterval,
                    soa.ExpireInterval,
                    soa.NegativeCachingTTL),
                SrvRecord srv => new SrvRecord(name, ttl, srv.Priority, srv.Weight, srv.Port, srv.Target),
                CAARecord caa => new CAARecord(name, ttl, caa.Flags, caa.Tag, caa.Value),
                _ => record,
            };
        }

        private static List<string> Tokenize(string input)
        {
            var result = new List<string>();
            var i = 0;
            while (i < input.Length)
            {
                while (i < input.Length && char.IsWhiteSpace(input[i]))
                {
                    i++;
                }

                if (i >= input.Length)
                {
                    break;
                }

                if (input[i] == '"')
                {
                    i++;
                    var start = i;
                    while (i < input.Length && input[i] != '"')
                    {
                        i++;
                    }
                    result.Add(input[start..i]);
                    if (i < input.Length && input[i] == '"')
                    {
                        i++;
                    }
                }
                else
                {
                    var start = i;
                    while (i < input.Length && !char.IsWhiteSpace(input[i]))
                    {
                        i++;
                    }
                    result.Add(input[start..i]);
                }
            }

            return result;
        }
    }
}
