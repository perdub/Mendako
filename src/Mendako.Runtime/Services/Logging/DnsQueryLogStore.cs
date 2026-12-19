using System.Net;
using System.Threading.Channels;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.DTOs;

namespace Mendako.Services
{
    public sealed class DnsQueryLogStore
    {
        public const int MaxEntries = 32_768;
        public const int MinCapacity = 512;
        public const int MaxCapacity = 262_144;
        public const string CapacitySettingKey = "dns_query_log_buffer_size";

        private DnsQueryLogItem[] _buffer = new DnsQueryLogItem[MaxEntries];
        private int _capacity = MaxEntries;
        private readonly Lock _lock = new();

        public int Capacity
        {
            get
            {
                lock (_lock)
                {
                    return _capacity;
                }
            }
        }

        public void Resize(int newCapacity)
        {
            var target = Math.Clamp(newCapacity, MinCapacity, MaxCapacity);
            lock (_lock)
            {
                if (target == _capacity)
                {
                    return;
                }

                var next = new DnsQueryLogItem[target];
                var toCopy = Math.Min(_count, target);
                var startOffset = _count - toCopy;
                for (var i = 0; i < toCopy; i++)
                {
                    next[i] = _buffer[(_head + startOffset + i) % _capacity];
                }

                _buffer = next;
                _capacity = target;
                _head = 0;
                _count = toCopy;
            }
        }
        private readonly Dictionary<long, Channel<DnsQueryStreamEvent>> _subscribers = [];
        private long _nextSubscriberId;
        private int _head;
        private int _count;
        private long _nextId;
        private long _totalLogged;
        private long _blockedLogged;
        private long _cachedLogged;
        private double _elapsedSumMs;

        public void Add(
            TransportProtocol protocol,
            IPAddress? clientIp,
            string? clientName,
            string? requestHost,
            DomainName? questionName,
            RecordType? queryType,
            ReturnCode? responseCode,
            bool isTruncated,
            string status,
            string? rule,
            double elapsedMs,
            DnsRecordBase[]? answers)
        {
            DnsQueryLogItem item;
            int totalInBuffer;
            bool hasSubscribers;

            lock (_lock)
            {
                var id = ++_nextId;
                var roundedMs = Math.Round(Math.Max(0, elapsedMs), 2);
                item = new DnsQueryLogItem(
                    Id: id,
                    TimestampUtc: DateTime.UtcNow,
                    ProtocolCode: protocol,
                    ClientIpAddress: clientIp,
                    ClientName: clientName,
                    RequestHost: requestHost,
                    QuestionName: questionName,
                    QueryTypeCode: queryType,
                    ResponseReturnCode: responseCode,
                    IsTruncated: isTruncated,
                    Status: status,
                    Rule: rule,
                    ElapsedMs: roundedMs,
                    RawAnswers: answers);

                var writeIndex = (_head + _count) % _capacity;
                var overwritten = _count == _capacity ? _buffer[writeIndex] : null;
                _buffer[writeIndex] = item;

                if (_count < _capacity)
                {
                    _count++;
                }
                else
                {
                    _head = (_head + 1) % _capacity;
                }

                _totalLogged++;
                _elapsedSumMs += roundedMs;
                if (string.Equals(status, "Blocked", StringComparison.OrdinalIgnoreCase))
                {
                    _blockedLogged++;
                }
                else if (string.Equals(status, "Cached", StringComparison.OrdinalIgnoreCase))
                {
                    _cachedLogged++;
                }

                if (overwritten is not null)
                {
                    _elapsedSumMs = Math.Max(0, _elapsedSumMs - overwritten.ElapsedMs);
                }

                totalInBuffer = _count;
                hasSubscribers = _subscribers.Count > 0;
            }

            // Format strings outside the lock and only when a WebSocket client is watching live.
            if (hasSubscribers)
            {
                var dto = MaterializeDto(item);
                var streamEvent = new DnsQueryStreamEvent(false, dto, totalInBuffer);
                lock (_lock)
                {
                    foreach (var channel in _subscribers.Values)
                    {
                        channel.Writer.TryWrite(streamEvent);
                    }
                }
            }
        }

        public (long SubscriptionId, ChannelReader<DnsQueryStreamEvent> Reader) Subscribe()
        {
            var channel = Channel.CreateBounded<DnsQueryStreamEvent>(new BoundedChannelOptions(2048)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });

            lock (_lock)
            {
                var id = ++_nextSubscriberId;
                _subscribers[id] = channel;
                return (id, channel.Reader);
            }
        }

        public void Unsubscribe(long subscriptionId)
        {
            lock (_lock)
            {
                if (_subscribers.Remove(subscriptionId, out var channel))
                {
                    channel.Writer.TryComplete();
                }
            }
        }

        public static bool MatchesFilter(
            DnsQueryLogEntryDto entry,
            string? status,
            string? protocol,
            string? search)
        {
            if (!MatchesBasicFilter(entry.Status, entry.Protocol, status, protocol))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(search) && !MatchesSearch(entry, search.Trim()))
            {
                return false;
            }

            return true;
        }

        public DnsQueryLogsResponseDto Query(
            int limit = 500,
            string? status = null,
            string? protocol = null,
            string? search = null,
            long? afterId = null)
        {
            var clampedLimit = Math.Clamp(limit, 1, MaxEntries);
            var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
            var collected = new List<DnsQueryLogItem>(Math.Min(clampedLimit, 512));

            int countSnapshot;
            long latestIdSnapshot;
            long totalLoggedSnapshot;
            long blockedLoggedSnapshot;
            long cachedLoggedSnapshot;
            double avgMsSnapshot;

            int capSnapshot;
            lock (_lock)
            {
                capSnapshot = _capacity;
                for (var i = _count - 1; i >= 0; i--)
                {
                    var index = (_head + i) % _capacity;
                    var item = _buffer[index];

                    if (afterId.HasValue && item.Id <= afterId.Value)
                    {
                        break;
                    }

                    if (!MatchesBasicFilter(item.Status, FormatProtocol(item.ProtocolCode), status, protocol))
                    {
                        continue;
                    }

                    collected.Add(item);
                    if (trimmedSearch is null && collected.Count >= clampedLimit)
                    {
                        break;
                    }
                }

                countSnapshot = _count;
                latestIdSnapshot = _nextId;
                totalLoggedSnapshot = _totalLogged;
                blockedLoggedSnapshot = _blockedLogged;
                cachedLoggedSnapshot = _cachedLogged;
                avgMsSnapshot = _count > 0 ? Math.Round(_elapsedSumMs / _count, 2) : 0;
            }

            // Format strings lazily outside the lock only for matching items.
            var matches = new List<DnsQueryLogEntryDto>(Math.Min(clampedLimit, collected.Count));
            foreach (var item in collected)
            {
                var dto = MaterializeDto(item);
                if (trimmedSearch is not null && !MatchesSearch(dto, trimmedSearch))
                {
                    continue;
                }

                matches.Add(dto);
                if (matches.Count >= clampedLimit)
                {
                    break;
                }
            }

            return new DnsQueryLogsResponseDto(
                Capacity: capSnapshot,
                TotalCount: countSnapshot,
                LatestId: latestIdSnapshot,
                TotalQueries: totalLoggedSnapshot,
                BlockedQueries: blockedLoggedSnapshot,
                CachedQueries: cachedLoggedSnapshot,
                AvgElapsedMs: avgMsSnapshot,
                Entries: matches);
        }

        public void Clear()
        {
            lock (_lock)
            {
                Array.Clear(_buffer);
                _head = 0;
                _count = 0;
                _totalLogged = 0;
                _blockedLogged = 0;
                _cachedLogged = 0;
                _elapsedSumMs = 0;

                var clearedEvent = new DnsQueryStreamEvent(true, null, 0);
                foreach (var channel in _subscribers.Values)
                {
                    channel.Writer.TryWrite(clearedEvent);
                }
            }
        }

        private static bool MatchesBasicFilter(
            string entryStatus,
            string entryProtocol,
            string? status,
            string? protocol)
        {
            if (!string.IsNullOrWhiteSpace(status)
                && !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(entryStatus, status.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(protocol)
                && !string.Equals(protocol, "all", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(entryProtocol, protocol.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        private static DnsQueryLogEntryDto MaterializeDto(DnsQueryLogItem item)
        {
            var domain = item.QuestionName?.ToString().TrimEnd('.') ?? string.Empty;
            if (string.IsNullOrEmpty(domain))
            {
                domain = "<root>";
            }

            var queryType = item.QueryTypeCode?.ToString().ToUpperInvariant() ?? "NONE";
            var responseCode = !item.ResponseReturnCode.HasValue
                ? "DROP"
                : item.IsTruncated
                    ? "TC=1"
                    : item.ResponseReturnCode.Value.ToString();

            var clientIp = item.ClientIpAddress?.ToString() ?? "unknown";
            var answers = FormatAnswers(item.RawAnswers);

            return new DnsQueryLogEntryDto(
                Id: item.Id,
                TimestampUtc: item.TimestampUtc,
                Protocol: FormatProtocol(item.ProtocolCode),
                ClientIp: clientIp,
                ClientName: item.ClientName,
                RequestHost: item.RequestHost,
                Domain: domain,
                QueryType: queryType,
                ResponseCode: responseCode,
                Status: item.Status,
                Rule: item.Rule,
                ElapsedMs: item.ElapsedMs,
                Answers: answers);
        }

        private static string FormatProtocol(TransportProtocol protocol) => protocol switch
        {
            TransportProtocol.Udp => "UDP",
            TransportProtocol.Tcp => "TCP",
            TransportProtocol.Tls => "DoT",
            TransportProtocol.Quic => "DoQ",
            TransportProtocol.Https => "DoH",
            _ => protocol.ToString(),
        };

        private static IReadOnlyList<string> FormatAnswers(DnsRecordBase[]? records)
        {
            if (records is null || records.Length == 0)
            {
                return [];
            }

            var count = Math.Min(8, records.Length);
            var hasMore = records.Length > 8;
            var list = new List<string>(count + (hasMore ? 1 : 0));
            for (var i = 0; i < count; i++)
            {
                var record = records[i];
                var formatted = record switch
                {
                    ARSoft.Tools.Net.Dns.ARecord a => $"A {a.Address}",
                    ARSoft.Tools.Net.Dns.AaaaRecord aaaa => $"AAAA {aaaa.Address}",
                    ARSoft.Tools.Net.Dns.CNameRecord cname => $"CNAME {cname.CanonicalName.ToString().TrimEnd('.')}",
                    ARSoft.Tools.Net.Dns.TxtRecord txt => $"TXT {txt.TextData}",
                    ARSoft.Tools.Net.Dns.UnknownRecord { RecordType: RecordType.Txt } unkTxt when Mendako.Dns.DnsRecordHelper.TryExtractTxtText(unkTxt, out var txtVal) => $"TXT {txtVal}",
                    ARSoft.Tools.Net.Dns.MxRecord mx => $"MX {mx.Preference} {mx.ExchangeDomainName.ToString().TrimEnd('.')}",
                    ARSoft.Tools.Net.Dns.NsRecord ns => $"NS {ns.NameServer.ToString().TrimEnd('.')}",
                    ARSoft.Tools.Net.Dns.PtrRecord ptr => $"PTR {ptr.PointerDomainName.ToString().TrimEnd('.')}",
                    _ => $"{record.RecordType} (ttl {record.TimeToLive}s)",
                };
                list.Add(formatted);
            }

            if (hasMore)
            {
                list.Add($"+{records.Length - count} more");
            }

            return list;
        }

        private static bool MatchesSearch(DnsQueryLogEntryDto entry, string needle)
        {
            return entry.Domain.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.ClientIp.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.QueryType.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.ResponseCode.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.Status.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || (entry.ClientName is not null && entry.ClientName.Contains(needle, StringComparison.OrdinalIgnoreCase))
                || (entry.Rule is not null && entry.Rule.Contains(needle, StringComparison.OrdinalIgnoreCase))
                || (entry.RequestHost is not null && entry.RequestHost.Contains(needle, StringComparison.OrdinalIgnoreCase))
                || entry.Answers.Any(a => a.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }

        private sealed record DnsQueryLogItem(
            long Id,
            DateTime TimestampUtc,
            TransportProtocol ProtocolCode,
            IPAddress? ClientIpAddress,
            string? ClientName,
            string? RequestHost,
            DomainName? QuestionName,
            RecordType? QueryTypeCode,
            ReturnCode? ResponseReturnCode,
            bool IsTruncated,
            string Status,
            string? Rule,
            double ElapsedMs,
            DnsRecordBase[]? RawAnswers);

        public sealed record DnsQueryStreamEvent(bool Cleared, DnsQueryLogEntryDto? Entry, int TotalCount);
    }
}
