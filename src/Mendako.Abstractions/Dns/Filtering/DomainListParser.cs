using System.Buffers;
using System.Net;

namespace Mendako.Dns.Filtering
{
    public static class DomainListParser
    {
        private static readonly SearchValues<char> AdGuardTerminators = SearchValues.Create("^$/?");
        public static List<DomainPattern> ParseLines(
            IEnumerable<string> lines,
            bool defaultMatchSubdomains = true,
            bool includeExceptions = false,
            bool forceAsException = false)
        {
            ArgumentNullException.ThrowIfNull(lines);

            var patterns = new List<DomainPattern>();
            foreach (var rawLine in lines)
            {
                if (TryParseLine(rawLine, defaultMatchSubdomains, out var pattern, includeExceptions))
                {
                    patterns.Add(forceAsException ? pattern with { IsException = true } : pattern);
                }
            }

            return patterns;
        }

        public static List<DomainPattern> ParseReader(
            TextReader reader,
            bool defaultMatchSubdomains = true,
            bool includeExceptions = false)
        {
            ArgumentNullException.ThrowIfNull(reader);

            var patterns = new List<DomainPattern>();
            string? rawLine;
            while ((rawLine = reader.ReadLine()) is not null)
            {
                if (TryParseLine(rawLine, defaultMatchSubdomains, out var pattern, includeExceptions))
                {
                    patterns.Add(pattern);
                }
            }

            return patterns;
        }

        public static bool TryParseLine(
            ReadOnlySpan<char> rawLine,
            bool defaultMatchSubdomains,
            out DomainPattern pattern,
            bool includeExceptions = false)
        {
            pattern = default;

            var line = rawLine.Trim();
            if (line.IsEmpty)
            {
                return false;
            }

            // Comments & AdGuard metadata/exception/element-hiding rules
            if (line[0] is '#' or '!' or ';' or '[')
            {
                return false;
            }

            // Strip inline comments
            var hashIdx = line.IndexOf('#');
            if (hashIdx >= 0)
            {
                line = line[..hashIdx].TrimEnd();
                if (line.IsEmpty)
                {
                    return false;
                }
            }

            // Handle AdGuard exception prefix (`@@||...` or `@@domain`)
            var isException = false;
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                if (!includeExceptions)
                {
                    return false;
                }

                isException = true;
                line = line[2..].TrimStart();
                if (line.IsEmpty)
                {
                    return false;
                }
            }

            // Ignore cosmetic/element hiding rules
            if (line.Contains("##", StringComparison.Ordinal) || line.Contains("#@#", StringComparison.Ordinal))
            {
                return false;
            }

            // AdGuard / ABP domain rule: ||domain.tld^ or ||domain.tld^$...
            if (line.StartsWith("||", StringComparison.Ordinal))
            {
                line = line[2..];
                var sepIdx = line.IndexOfAny(AdGuardTerminators);
                if (sepIdx >= 0)
                {
                    var modifierSlice = line[sepIdx..];
                    // Skip rules with complex modifiers (e.g. $client=, $badfilter) unless plain ^ or $all/$important
                    if (modifierSlice.Contains('$')
                        && !modifierSlice.Equals("^$all", StringComparison.OrdinalIgnoreCase)
                        && !modifierSlice.Equals("^$important", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    line = line[..sepIdx];
                }

                return TryNormalizeDomain(line, matchSubdomains: true, isException, out pattern);
            }

            // Hosts-file entry: <IP> <domain> [aliases...]
            var wsIdx = line.IndexOfAny(' ', '\t');
            if (wsIdx > 0)
            {
                var firstToken = line[..wsIdx];
                if (IPAddress.TryParse(firstToken, out _))
                {
                    var rest = line[(wsIdx + 1)..].TrimStart();
                    if (rest.IsEmpty)
                    {
                        return false;
                    }

                    var nextWs = rest.IndexOfAny(' ', '\t');
                    var hostSlice = nextWs >= 0 ? rest[..nextWs] : rest;
                    if (IsLocalHostsNoise(hostSlice))
                    {
                        return false;
                    }

                    return TryNormalizeDomain(hostSlice, defaultMatchSubdomains, isException, out pattern);
                }

                return false;
            }

            // Wildcard syntax: *.domain.tld or .domain.tld
            if (line.StartsWith("*.", StringComparison.Ordinal))
            {
                return TryNormalizeDomain(line[2..], matchSubdomains: true, isException, out pattern);
            }

            if (line.StartsWith('.'))
            {
                return TryNormalizeDomain(line[1..], matchSubdomains: true, isException, out pattern);
            }

            // v2fly/domain-list-community syntax: full:domain.tld, domain:domain.tld (with optional trailing @attr tags)
            if (line.StartsWith("full:", StringComparison.OrdinalIgnoreCase))
            {
                return TryNormalizeDomain(StripTrailingTag(line[5..]), matchSubdomains: false, isException, out pattern);
            }

            if (line.StartsWith("domain:", StringComparison.OrdinalIgnoreCase))
            {
                return TryNormalizeDomain(StripTrailingTag(line[7..]), matchSubdomains: true, isException, out pattern);
            }

            return TryNormalizeDomain(line, defaultMatchSubdomains, isException, out pattern);
        }

        private static ReadOnlySpan<char> StripTrailingTag(ReadOnlySpan<char> value)
        {
            var trimmed = value.TrimStart();
            var wsIdx = trimmed.IndexOfAny(' ', '\t');
            return wsIdx >= 0 ? trimmed[..wsIdx] : trimmed;
        }

        private static bool IsLocalHostsNoise(ReadOnlySpan<char> host)
        {
            return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || host.Equals("localhost.localdomain", StringComparison.OrdinalIgnoreCase)
                || host.Equals("local", StringComparison.OrdinalIgnoreCase)
                || host.Equals("broadcasthost", StringComparison.OrdinalIgnoreCase)
                || host.Equals("ip6-localhost", StringComparison.OrdinalIgnoreCase)
                || host.Equals("ip6-loopback", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryNormalizeDomain(ReadOnlySpan<char> raw, bool matchSubdomains, bool isException, out DomainPattern pattern)
        {
            pattern = default;
            var span = raw.Trim().Trim('.');
            if (span.IsEmpty || span.Length > 253)
            {
                return false;
            }

            Span<char> buffer = stackalloc char[span.Length];
            for (var i = 0; i < span.Length; i++)
            {
                var c = span[i];
                if (c is >= 'A' and <= 'Z')
                {
                    buffer[i] = (char)(c | 0x20);
                    continue;
                }

                if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.')
                {
                    buffer[i] = c;
                    continue;
                }

                return false;
            }

            // Avoid bare IP literals being inserted as domains
            if (IPAddress.TryParse(buffer, out _))
            {
                return false;
            }

            pattern = new DomainPattern(new string(buffer), matchSubdomains, isException);
            return true;
        }
    }
}
