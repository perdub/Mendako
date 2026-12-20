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

        public static void ParseLinesInto(
            IEnumerable<string> lines,
            FlatDomainTrie.Builder builder,
            bool defaultMatchSubdomains = true,
            bool includeExceptions = false,
            bool forceAsException = false)
        {
            ArgumentNullException.ThrowIfNull(lines);
            ArgumentNullException.ThrowIfNull(builder);

            Span<char> scratch = stackalloc char[256];
            foreach (var rawLine in lines)
            {
                if (TryParseLineSpan(
                    rawLine,
                    defaultMatchSubdomains,
                    scratch,
                    out var domainLen,
                    out var matchSubdomains,
                    out var isException,
                    includeExceptions))
                {
                    builder.Add(scratch[..domainLen], matchSubdomains, forceAsException || isException);
                }
            }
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

        public static void ParseReaderInto(
            TextReader reader,
            FlatDomainTrie.Builder builder,
            bool defaultMatchSubdomains = true,
            bool includeExceptions = false,
            bool forceAsException = false)
        {
            ArgumentNullException.ThrowIfNull(reader);
            ArgumentNullException.ThrowIfNull(builder);

            const int MaxLineBufferChars = 32768;
            var buffer = ArrayPool<char>.Shared.Rent(MaxLineBufferChars);
            Span<char> scratch = stackalloc char[256];
            try
            {
                var buffered = 0;
                var skippingLongLine = false;

                while (true)
                {
                    var read = reader.Read(buffer, buffered, MaxLineBufferChars - buffered);
                    var total = buffered + read;
                    if (total == 0)
                    {
                        break;
                    }

                    var start = 0;
                    var span = buffer.AsSpan(0, total);
                    while (true)
                    {
                        var relLf = span[start..].IndexOf('\n');
                        if (relLf < 0)
                        {
                            break;
                        }

                        var lineEnd = start + relLf;
                        if (skippingLongLine)
                        {
                            skippingLongLine = false;
                        }
                        else
                        {
                            var lineSpan = span[start..lineEnd];
                            if (TryParseLineSpan(
                                lineSpan,
                                defaultMatchSubdomains,
                                scratch,
                                out var domainLen,
                                out var matchSubdomains,
                                out var isException,
                                includeExceptions))
                            {
                                builder.Add(scratch[..domainLen], matchSubdomains, forceAsException || isException);
                            }
                        }

                        start = lineEnd + 1;
                    }

                    if (read == 0)
                    {
                        if (!skippingLongLine && start < total)
                        {
                            var tail = span[start..total];
                            if (TryParseLineSpan(
                                tail,
                                defaultMatchSubdomains,
                                scratch,
                                out var domainLen,
                                out var matchSubdomains,
                                out var isException,
                                includeExceptions))
                            {
                                builder.Add(scratch[..domainLen], matchSubdomains, forceAsException || isException);
                            }
                        }

                        break;
                    }

                    var remaining = total - start;
                    if (remaining == MaxLineBufferChars)
                    {
                        // Discard lines longer than 32 KB (never valid domain rules) without growing buffers.
                        buffered = 0;
                        skippingLongLine = true;
                    }
                    else
                    {
                        if (remaining > 0 && start > 0)
                        {
                            span.Slice(start, remaining).CopyTo(buffer);
                        }

                        buffered = remaining;
                    }
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer);
            }
        }

        public static bool TryParseLine(
            ReadOnlySpan<char> rawLine,
            bool defaultMatchSubdomains,
            out DomainPattern pattern,
            bool includeExceptions = false)
        {
            Span<char> scratch = stackalloc char[256];
            if (TryParseLineSpan(
                rawLine,
                defaultMatchSubdomains,
                scratch,
                out var domainLength,
                out var matchSubdomains,
                out var isException,
                includeExceptions))
            {
                pattern = new DomainPattern(new string(scratch[..domainLength]), matchSubdomains, isException);
                return true;
            }

            pattern = default;
            return false;
        }

        public static bool TryParseLineSpan(
            ReadOnlySpan<char> rawLine,
            bool defaultMatchSubdomains,
            Span<char> normalizedDomainBuffer,
            out int domainLength,
            out bool matchSubdomains,
            out bool isException,
            bool includeExceptions = false)
        {
            domainLength = 0;
            matchSubdomains = false;
            isException = false;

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

                matchSubdomains = true;
                return TryNormalizeDomainSpan(line, normalizedDomainBuffer, out domainLength);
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

                    matchSubdomains = defaultMatchSubdomains;
                    return TryNormalizeDomainSpan(hostSlice, normalizedDomainBuffer, out domainLength);
                }

                return false;
            }

            // Wildcard syntax: *.domain.tld or .domain.tld
            if (line.StartsWith("*.", StringComparison.Ordinal))
            {
                matchSubdomains = true;
                return TryNormalizeDomainSpan(line[2..], normalizedDomainBuffer, out domainLength);
            }

            if (line.StartsWith('.'))
            {
                matchSubdomains = true;
                return TryNormalizeDomainSpan(line[1..], normalizedDomainBuffer, out domainLength);
            }

            // v2fly/domain-list-community syntax: full:domain.tld, domain:domain.tld (with optional trailing @attr tags)
            if (line.StartsWith("full:", StringComparison.OrdinalIgnoreCase))
            {
                matchSubdomains = false;
                return TryNormalizeDomainSpan(StripTrailingTag(line[5..]), normalizedDomainBuffer, out domainLength);
            }

            if (line.StartsWith("domain:", StringComparison.OrdinalIgnoreCase))
            {
                matchSubdomains = true;
                return TryNormalizeDomainSpan(StripTrailingTag(line[7..]), normalizedDomainBuffer, out domainLength);
            }

            matchSubdomains = defaultMatchSubdomains;
            return TryNormalizeDomainSpan(line, normalizedDomainBuffer, out domainLength);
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

        private static bool TryNormalizeDomainSpan(ReadOnlySpan<char> raw, Span<char> destination, out int length)
        {
            length = 0;
            var span = raw.Trim().Trim('.');
            if (span.IsEmpty || span.Length > 253 || destination.Length < span.Length)
            {
                return false;
            }

            var slice = destination[..span.Length];
            for (var i = 0; i < span.Length; i++)
            {
                var c = span[i];
                if (c is >= 'A' and <= 'Z')
                {
                    slice[i] = (char)(c | 0x20);
                    continue;
                }

                if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.')
                {
                    slice[i] = c;
                    continue;
                }

                return false;
            }

            // Avoid bare IP literals being inserted as domains
            if (IPAddress.TryParse(slice, out _))
            {
                return false;
            }

            length = span.Length;
            return true;
        }
    }
}
