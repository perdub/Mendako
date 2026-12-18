using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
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
                        var rawVal = rawSpec.Trim();
                        // Preserve multi-quoted TXT chunks ("part1" "part2") or UTF-8 multi-word string before TTL token
                        var lastSpace = rawVal.LastIndexOfAny([' ', '\t']);
                        var textPart = lastSpace > 4 ? rawVal[4..lastSpace].Trim() : tokens[1];
                        return [CreateTxtRecord(recordName, ttl, textPart, allowMultiQuoted: true)];
                    }

                    var rawFull = rawSpec.Trim();
                    var fullTextPart = rawFull.Length > 4 ? rawFull[4..].Trim() : tokens[1];
                    return [CreateTxtRecord(recordName, ttl, fullTextPart, allowMultiQuoted: true)];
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

        public static void RestoreQuestionCasing(DnsMessage? request, DnsMessage? response)
        {
            if (request is null || request.Questions.Count == 0 || response is null)
            {
                return;
            }

            var originalName = request.Questions[0].Name;
            if (response.Questions.Count > 0)
            {
                var respQuestion = response.Questions[0];
                if (!AreLabelsEqual(respQuestion.Name, originalName, StringComparison.Ordinal)
                    && AreLabelsEqual(respQuestion.Name, originalName, StringComparison.OrdinalIgnoreCase))
                {
                    response.Questions[0] = new DnsQuestion(originalName, respQuestion.RecordType, respQuestion.RecordClass);
                }
            }

            if (response.AnswerRecords.Count > 0)
            {
                RestoreRecordListCasing(response.AnswerRecords, originalName);
            }

            if (response.AuthorityRecords.Count > 0)
            {
                RestoreRecordListCasing(response.AuthorityRecords, originalName);
            }
        }

        public static int EstimateMessageBytes(DnsMessage? message)
        {
            if (message is null)
            {
                return 0;
            }

            var seenSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var total = 12; // DNS header

            foreach (var q in message.Questions)
            {
                total += EstimateCompressedDomainNameBytes(q.Name, seenSuffixes) + 4;
            }

            foreach (var r in message.AnswerRecords)
            {
                total += EstimateRecordBytes(r, seenSuffixes);
            }

            foreach (var r in message.AuthorityRecords)
            {
                total += EstimateRecordBytes(r, seenSuffixes);
            }

            var hasExplicitOpt = false;
            foreach (var r in message.AdditionalRecords)
            {
                if (r is OptRecord)
                {
                    hasExplicitOpt = true;
                }
                total += EstimateRecordBytes(r, seenSuffixes);
            }

            if (message.IsEDnsEnabled && !hasExplicitOpt)
            {
                total += 11;
            }

            return total;
        }

        private static int EstimateRecordBytes(DnsRecordBase record, HashSet<string> seenSuffixes)
        {
            if (record is OptRecord opt)
            {
                return 11 + ((opt.Options?.Count ?? 0) * 8);
            }

            var rrHeader = EstimateCompressedDomainNameBytes(record.Name, seenSuffixes) + 10;
            var rdata = record switch
            {
                ARecord => 4,
                AaaaRecord => 16,
                CNameRecord cname => EstimateCompressedDomainNameBytes(cname.CanonicalName, seenSuffixes),
                NsRecord ns => EstimateCompressedDomainNameBytes(ns.NameServer, seenSuffixes),
                PtrRecord ptr => EstimateCompressedDomainNameBytes(ptr.PointerDomainName, seenSuffixes),
                MxRecord mx => 2 + EstimateCompressedDomainNameBytes(mx.ExchangeDomainName, seenSuffixes),
                SoaRecord soa => EstimateCompressedDomainNameBytes(soa.MasterName, seenSuffixes)
                    + EstimateCompressedDomainNameBytes(soa.ResponsibleName, seenSuffixes)
                    + 20,
                SrvRecord srv => 6 + EstimateUncompressedDomainNameBytes(srv.Target),
                TxtRecord txt => EstimateTxtRDataBytes(txt),
                UnknownRecord { RecordType: RecordType.Txt } unk => unk.RecordData?.Length ?? 1,
                UnknownRecord unk => unk.RecordData?.Length ?? 0,
                CAARecord caa => 2 + Encoding.ASCII.GetByteCount(caa.Tag ?? string.Empty) + Encoding.UTF8.GetByteCount(caa.Value ?? string.Empty),
                _ => 64,
            };

            return rrHeader + rdata;
        }

        private static int EstimateTxtRDataBytes(TxtRecord txt)
        {
            if (txt.TextParts is not null)
            {
                var bytes = 0;
                var hasAny = false;
                foreach (var part in txt.TextParts)
                {
                    hasAny = true;
                    bytes += 1 + Encoding.UTF8.GetByteCount(part ?? string.Empty);
                }

                if (hasAny)
                {
                    return bytes;
                }
            }

            return 1 + Encoding.UTF8.GetByteCount(txt.TextData ?? string.Empty);
        }

        private static int EstimateUncompressedDomainNameBytes(DomainName? name)
        {
            var raw = name?.ToString().TrimEnd('.');
            if (string.IsNullOrEmpty(raw))
            {
                return 1;
            }

            var labels = raw.Split('.');
            var len = 1; // trailing root zero byte
            foreach (var label in labels)
            {
                len += 1 + Encoding.ASCII.GetByteCount(label);
            }
            return len;
        }

        private static int EstimateCompressedDomainNameBytes(DomainName? name, HashSet<string> seenSuffixes)
        {
            var raw = name?.ToString().TrimEnd('.');
            if (string.IsNullOrEmpty(raw))
            {
                return 1;
            }

            var labels = raw.Split('.');
            var bytes = 0;
            for (var i = 0; i < labels.Length; i++)
            {
                var suffix = string.Join('.', labels, i, labels.Length - i);
                if (!seenSuffixes.Add(suffix))
                {
                    return bytes + 2; // 2-byte compression pointer
                }

                bytes += 1 + Encoding.ASCII.GetByteCount(labels[i]);
            }

            return bytes + 1; // root terminator
        }

        private static bool AreLabelsEqual(DomainName left, DomainName right, StringComparison comparison)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            var a = left.Labels;
            var b = right.Labels;
            if (a.Length != b.Length)
            {
                return false;
            }

            for (var i = 0; i < a.Length; i++)
            {
                if (!string.Equals(a[i], b[i], comparison))
                {
                    return false;
                }
            }

            return true;
        }

        private static void RestoreRecordListCasing(
            List<DnsRecordBase> records,
            DomainName originalName)
        {
            for (var i = 0; i < records.Count; i++)
            {
                var rec = records[i];
                if (rec is OptRecord)
                {
                    continue;
                }

                if (!AreLabelsEqual(rec.Name, originalName, StringComparison.Ordinal)
                    && AreLabelsEqual(rec.Name, originalName, StringComparison.OrdinalIgnoreCase))
                {
                    records[i] = CloneRecord(rec, rec.TimeToLive, originalName);
                }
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
                HttpsRecord https => new HttpsRecord(name, ttl, https.Priority, https.Target, https.Parameters),
                SvcBRecord svcb => new SvcBRecord(name, ttl, svcb.Priority, svcb.Target, svcb.Parameters),
                DNameRecord dname => new DNameRecord(name, ttl, dname.Target),
                RrSigRecord rrsig => new RrSigRecord(
                    name,
                    rrsig.RecordClass,
                    ttl,
                    rrsig.TypeCovered,
                    rrsig.Algorithm,
                    rrsig.Labels,
                    rrsig.OriginalTimeToLive,
                    rrsig.SignatureExpiration,
                    rrsig.SignatureInception,
                    rrsig.KeyTag,
                    rrsig.SignersName,
                    rrsig.Signature),
                DnsKeyRecord dnskey => new DnsKeyRecord(
                    name,
                    dnskey.RecordClass,
                    ttl,
                    dnskey.Flags,
                    dnskey.Protocol,
                    dnskey.Algorithm,
                    dnskey.PublicKey,
                    dnskey.PrivateKey),
                DsRecord ds => new DsRecord(name, ds.RecordClass, ttl, ds.KeyTag, ds.Algorithm, ds.DigestType, ds.Digest),
                CDnsKeyRecord cdnskey => new CDnsKeyRecord(
                    name,
                    cdnskey.RecordClass,
                    ttl,
                    cdnskey.Flags,
                    cdnskey.Protocol,
                    cdnskey.Algorithm,
                    cdnskey.PublicKey,
                    cdnskey.PrivateKey),
                CDsRecord cds => new CDsRecord(name, cds.RecordClass, ttl, cds.KeyTag, cds.Algorithm, cds.DigestType, cds.Digest),
                NSecRecord nsec => new NSecRecord(name, nsec.RecordClass, ttl, nsec.NextDomainName, nsec.Types),
                NSec3Record nsec3 => new NSec3Record(
                    name,
                    nsec3.RecordClass,
                    ttl,
                    nsec3.HashAlgorithm,
                    nsec3.Flags,
                    nsec3.Iterations,
                    nsec3.Salt,
                    nsec3.NextHashedOwner,
                    nsec3.Types),
                NSec3ParamRecord nsec3Param => new NSec3ParamRecord(
                    name,
                    nsec3Param.RecordClass,
                    ttl,
                    nsec3Param.HashAlgorithm,
                    nsec3Param.Flags,
                    nsec3Param.Iterations,
                    nsec3Param.Salt),
                TlsaRecord tlsa => new TlsaRecord(
                    name,
                    ttl,
                    tlsa.CertificateUsage,
                    tlsa.Selector,
                    tlsa.MatchingType,
                    tlsa.CertificateAssociationData),
                NaptrRecord naptr => new NaptrRecord(
                    name,
                    ttl,
                    naptr.Order,
                    naptr.Preference,
                    naptr.Flags,
                    naptr.Services,
                    naptr.RegExp,
                    naptr.Replacement),
                SshFpRecord sshfp => new SshFpRecord(name, ttl, sshfp.Algorithm, sshfp.FingerPrintType, sshfp.FingerPrint),
                UriRecord uri => new UriRecord(name, ttl, uri.Priority, uri.Weight, uri.Target),
                UnknownRecord unknown => new UnknownRecord(name, unknown.RecordType, unknown.RecordClass, ttl, unknown.RecordData),
                _ => record,
            };
        }

        public static int ComputeAdjustedTtl(int currentTtl, int minTtl, int maxTtl, int overrideTtl)
        {
            if (overrideTtl > 0)
            {
                return overrideTtl;
            }

            var ttl = Math.Max(0, currentTtl);
            if (minTtl > 0 && ttl < minTtl)
            {
                ttl = minTtl;
            }

            if (maxTtl > 0 && ttl > maxTtl)
            {
                ttl = maxTtl;
            }

            return ttl;
        }

        /// <summary>
        /// Rewrites TTL fields in-place across Answer, Authority, and Additional sections (excluding OPT)
        /// of a DNS wire-format message.
        /// </summary>
        public static bool TryRewriteWireTtls(Span<byte> wirePacket, int minTtl, int maxTtl, int overrideTtl)
        {
            if (wirePacket.Length < 12)
            {
                return false;
            }

            var qdCount = BinaryPrimitives.ReadUInt16BigEndian(wirePacket[4..]);
            var rrCount = BinaryPrimitives.ReadUInt16BigEndian(wirePacket[6..])
                + BinaryPrimitives.ReadUInt16BigEndian(wirePacket[8..])
                + BinaryPrimitives.ReadUInt16BigEndian(wirePacket[10..]);

            var offset = 12;
            for (var q = 0; q < qdCount; q++)
            {
                if (!TrySkipWireDomainName(wirePacket, ref offset) || offset + 4 > wirePacket.Length)
                {
                    return false;
                }

                offset += 4; // QTYPE + QCLASS
            }

            for (var i = 0; i < rrCount; i++)
            {
                if (!TrySkipWireDomainName(wirePacket, ref offset) || offset + 10 > wirePacket.Length)
                {
                    return false;
                }

                var rrType = BinaryPrimitives.ReadUInt16BigEndian(wirePacket[offset..]);
                var rdLength = BinaryPrimitives.ReadUInt16BigEndian(wirePacket[(offset + 8)..]);
                if (offset + 10 + rdLength > wirePacket.Length)
                {
                    return false;
                }

                if (rrType != (ushort)RecordType.Opt)
                {
                    var currentTtl = BinaryPrimitives.ReadInt32BigEndian(wirePacket[(offset + 4)..]);
                    var nextTtl = ComputeAdjustedTtl(currentTtl, minTtl, maxTtl, overrideTtl);
                    if (nextTtl != currentTtl)
                    {
                        BinaryPrimitives.WriteInt32BigEndian(wirePacket[(offset + 4)..], nextTtl);
                    }
                }

                offset += 10 + rdLength;
            }

            return true;
        }

        private static bool TrySkipWireDomainName(ReadOnlySpan<byte> packet, ref int offset)
        {
            var steps = 0;
            while (offset < packet.Length)
            {
                var len = packet[offset];
                if (len == 0)
                {
                    offset++;
                    return true;
                }

                if ((len & 0xC0) == 0xC0)
                {
                    if (offset + 2 > packet.Length)
                    {
                        return false;
                    }

                    offset += 2;
                    return true;
                }

                if ((len & 0xC0) != 0 || offset + 1 + len > packet.Length || ++steps > 128)
                {
                    return false;
                }

                offset += 1 + len;
            }

            return false;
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

        /// <summary>
        /// Builds a DNS TXT record with full UTF-8 encoding and RFC 1035 &lt;=255-byte chunking.
        /// Uses standard <see cref="TxtRecord"/> for single short ASCII strings and raw wire <see cref="UnknownRecord"/>
        /// (<see cref="RecordType.Txt"/>) whenever UTF-8 non-ASCII bytes or multi-chunk encoding are required
        /// so <c>ARSoft.Tools.Net</c> does not coerce UTF-8 to <c>'?'</c>.
        /// </summary>
        public static DnsRecordBase CreateTxtRecord(
            DomainName recordName,
            int ttl,
            string rawValue,
            bool allowMultiQuoted = true)
        {
            var segments = ParseTxtInputSegments(rawValue, allowMultiQuoted);
            return CreateTxtRecordFromSegments(recordName, ttl, segments);
        }

        public static DnsRecordBase CreateTxtRecordFromSegments(
            DomainName recordName,
            int ttl,
            IReadOnlyList<string> segments)
        {
            var normalizedTtl = Math.Max(0, ttl);
            var chunks = new List<string>(segments.Count);
            var needsRawWire = false;

            if (segments.Count == 0)
            {
                return new TxtRecord(recordName, normalizedTtl, string.Empty);
            }

            foreach (var segment in segments)
            {
                var safe = segment ?? string.Empty;
                if (ContainsNonAscii(safe))
                {
                    needsRawWire = true;
                }

                SplitIntoUtf8Chunks(safe, chunks);
            }

            if (chunks.Count == 0)
            {
                return new TxtRecord(recordName, normalizedTtl, string.Empty);
            }

            if (!needsRawWire && chunks.Count == 1)
            {
                return new TxtRecord(recordName, normalizedTtl, chunks[0]);
            }

            return new UnknownRecord(
                recordName,
                RecordType.Txt,
                RecordClass.INet,
                normalizedTtl,
                EncodeTxtWireRdata(chunks));
        }

        public static bool TryExtractTxtParts(DnsRecordBase record, out IReadOnlyList<string> parts)
        {
            if (record is TxtRecord txt)
            {
                var list = new List<string>();
                if (txt.TextParts is not null)
                {
                    foreach (var p in txt.TextParts)
                    {
                        list.Add(p ?? string.Empty);
                    }
                }

                if (list.Count == 0 && txt.TextData is not null)
                {
                    list.Add(txt.TextData);
                }

                parts = list;
                return true;
            }

            if (record is UnknownRecord { RecordType: RecordType.Txt } unk)
            {
                parts = DecodeTxtWireRdata(unk.RecordData);
                return true;
            }

            parts = [];
            return false;
        }

        public static bool TryExtractTxtText(DnsRecordBase record, out string text)
        {
            if (TryExtractTxtParts(record, out var parts))
            {
                text = parts.Count switch
                {
                    0 => string.Empty,
                    1 => parts[0],
                    _ => string.Concat(parts),
                };
                return true;
            }

            text = string.Empty;
            return false;
        }

        public static byte[] EncodeTxtWireRdata(IReadOnlyList<string> chunks)
        {
            if (chunks.Count == 0)
            {
                return [0x00];
            }

            var byteChunks = new List<byte[]>(chunks.Count);
            var totalLen = 0;

            foreach (var chunk in chunks)
            {
                var utf8 = Encoding.UTF8.GetBytes(chunk ?? string.Empty);
                if (utf8.Length <= 255)
                {
                    byteChunks.Add(utf8);
                    totalLen += 1 + utf8.Length;
                    continue;
                }

                var subChunks = new List<string>();
                SplitIntoUtf8Chunks(chunk ?? string.Empty, subChunks);
                foreach (var sub in subChunks)
                {
                    var subBytes = Encoding.UTF8.GetBytes(sub);
                    byteChunks.Add(subBytes);
                    totalLen += 1 + subBytes.Length;
                }
            }

            var rdata = new byte[totalLen];
            var pos = 0;
            foreach (var bytes in byteChunks)
            {
                rdata[pos++] = (byte)bytes.Length;
                if (bytes.Length > 0)
                {
                    Buffer.BlockCopy(bytes, 0, rdata, pos, bytes.Length);
                    pos += bytes.Length;
                }
            }

            return rdata;
        }

        public static IReadOnlyList<string> DecodeTxtWireRdata(ReadOnlySpan<byte> rdata)
        {
            if (rdata.Length == 0)
            {
                return [string.Empty];
            }

            var parts = new List<string>();
            var pos = 0;
            while (pos < rdata.Length)
            {
                var len = rdata[pos++];
                if (pos + len > rdata.Length)
                {
                    // Fallback if malformed: decode remaining bytes cleanly as UTF-8
                    parts.Add(Encoding.UTF8.GetString(rdata[pos..]));
                    break;
                }

                parts.Add(Encoding.UTF8.GetString(rdata.Slice(pos, len)));
                pos += len;
            }

            return parts;
        }

        /// <summary>
        /// Replaces ASCII-coerced <see cref="TxtRecord"/> instances in a parsed upstream DNS response
        /// with lossless UTF-8 <see cref="UnknownRecord"/> (<see cref="RecordType.Txt"/>) entries whenever
        /// raw wire RDATA contains non-ASCII UTF-8 bytes or multi-part chunks &gt; 255 bytes.
        /// </summary>
        public static void PatchUtf8TxtRecordsFromWire(ReadOnlySpan<byte> wirePacket, DnsMessage parsed)
        {
            if (wirePacket.Length < 12)
            {
                return;
            }

            var hasTxt = parsed.AnswerRecords.Any(static r => r is TxtRecord)
                || parsed.AuthorityRecords.Any(static r => r is TxtRecord)
                || parsed.AdditionalRecords.Any(static r => r is TxtRecord);
            if (!hasTxt)
            {
                return;
            }

            var qdCount = BinaryPrimitives.ReadUInt16BigEndian(wirePacket[4..]);
            var anCount = BinaryPrimitives.ReadUInt16BigEndian(wirePacket[6..]);
            var nsCount = BinaryPrimitives.ReadUInt16BigEndian(wirePacket[8..]);
            var arCount = BinaryPrimitives.ReadUInt16BigEndian(wirePacket[10..]);

            var offset = 12;
            for (var q = 0; q < qdCount; q++)
            {
                if (!TrySkipWireDomainName(wirePacket, ref offset) || offset + 4 > wirePacket.Length)
                {
                    return;
                }
                offset += 4;
            }

            if (!PatchSectionTxtRecords(wirePacket, ref offset, anCount, parsed.AnswerRecords))
            {
                return;
            }

            if (!PatchSectionTxtRecords(wirePacket, ref offset, nsCount, parsed.AuthorityRecords))
            {
                return;
            }

            PatchSectionTxtRecords(wirePacket, ref offset, arCount, parsed.AdditionalRecords);
        }

        private static bool PatchSectionTxtRecords(
            ReadOnlySpan<byte> wirePacket,
            ref int offset,
            int wireCount,
            List<DnsRecordBase> sectionRecords)
        {
            var searchStart = 0;
            for (var i = 0; i < wireCount; i++)
            {
                if (!TrySkipWireDomainName(wirePacket, ref offset) || offset + 10 > wirePacket.Length)
                {
                    return false;
                }

                var rrType = BinaryPrimitives.ReadUInt16BigEndian(wirePacket[offset..]);
                var rdLength = BinaryPrimitives.ReadUInt16BigEndian(wirePacket[(offset + 8)..]);
                var rdataStart = offset + 10;
                if (rdataStart + rdLength > wirePacket.Length)
                {
                    return false;
                }

                if (rrType != (ushort)RecordType.Opt)
                {
                    for (var idx = searchStart; idx < sectionRecords.Count; idx++)
                    {
                        var rec = sectionRecords[idx];
                        if ((ushort)rec.RecordType != rrType)
                        {
                            continue;
                        }

                        searchStart = idx + 1;
                        if (rec is TxtRecord txt)
                        {
                            var rdata = wirePacket.Slice(rdataStart, rdLength);
                            if (ContainsNonAscii(rdata))
                            {
                                sectionRecords[idx] = new UnknownRecord(
                                    txt.Name,
                                    RecordType.Txt,
                                    txt.RecordClass,
                                    txt.TimeToLive,
                                    rdata.ToArray());
                            }
                        }

                        break;
                    }
                }

                offset = rdataStart + rdLength;
            }

            return true;
        }

        private static List<string> ParseTxtInputSegments(string rawValue, bool allowMultiQuoted)
        {
            var trimmed = (rawValue ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                return [string.Empty];
            }

            if (!allowMultiQuoted || !trimmed.StartsWith('"'))
            {
                return [trimmed];
            }

            var segments = new List<string>();
            var i = 0;
            while (i < trimmed.Length)
            {
                while (i < trimmed.Length && char.IsWhiteSpace(trimmed[i]))
                {
                    i++;
                }

                if (i >= trimmed.Length)
                {
                    break;
                }

                if (trimmed[i] != '"')
                {
                    return [trimmed];
                }

                i++;
                var sb = new StringBuilder();
                var closed = false;
                while (i < trimmed.Length)
                {
                    var ch = trimmed[i++];
                    if (ch == '\\' && i < trimmed.Length)
                    {
                        var next = trimmed[i++];
                        sb.Append(next switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            _ => next,
                        });
                        continue;
                    }

                    if (ch == '"')
                    {
                        closed = true;
                        break;
                    }

                    sb.Append(ch);
                }

                if (!closed)
                {
                    return [trimmed];
                }

                segments.Add(sb.ToString());
            }

            return segments.Count > 0 ? segments : [trimmed];
        }

        private static void SplitIntoUtf8Chunks(string text, List<string> output)
        {
            if (text.Length == 0)
            {
                output.Add(string.Empty);
                return;
            }

            if (Encoding.UTF8.GetByteCount(text) <= 255)
            {
                output.Add(text);
                return;
            }

            var startIdx = 0;
            var chunkBytes = 0;
            var i = 0;

            while (i < text.Length)
            {
                var charLen = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])
                    ? 2
                    : 1;
                var byteLen = Encoding.UTF8.GetByteCount(text.AsSpan(i, charLen));

                if (chunkBytes + byteLen > 255 && i > startIdx)
                {
                    output.Add(text[startIdx..i]);
                    startIdx = i;
                    chunkBytes = 0;
                }

                chunkBytes += byteLen;
                i += charLen;
            }

            if (startIdx < text.Length)
            {
                output.Add(text[startIdx..]);
            }
        }

        private static bool ContainsNonAscii(string value)
        {
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] > 0x7F)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ContainsNonAscii(ReadOnlySpan<byte> bytes)
        {
            for (var i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] >= 0x80)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
