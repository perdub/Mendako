using System.Threading.Channels;
using Mendako.DTOs;

namespace Mendako.Services
{
    public sealed class DnsQueryLogStore
    {
        public const int MaxEntries = 32_768;

        private readonly DnsQueryLogEntryDto[] _buffer = new DnsQueryLogEntryDto[MaxEntries];
        private readonly Lock _lock = new();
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
            string protocol,
            string clientIp,
            string? clientName,
            string? requestHost,
            string domain,
            string queryType,
            string responseCode,
            string status,
            string? rule,
            double elapsedMs,
            IReadOnlyList<string> answers)
        {
            lock (_lock)
            {
                var id = ++_nextId;
                var roundedMs = Math.Round(Math.Max(0, elapsedMs), 2);
                var entry = new DnsQueryLogEntryDto(
                    Id: id,
                    TimestampUtc: DateTime.UtcNow,
                    Protocol: protocol,
                    ClientIp: clientIp,
                    ClientName: clientName,
                    RequestHost: requestHost,
                    Domain: domain,
                    QueryType: queryType,
                    ResponseCode: responseCode,
                    Status: status,
                    Rule: rule,
                    ElapsedMs: roundedMs,
                    Answers: answers);

                var writeIndex = (_head + _count) % MaxEntries;
                var overwritten = _count == MaxEntries ? _buffer[writeIndex] : null;
                _buffer[writeIndex] = entry;

                if (_count < MaxEntries)
                {
                    _count++;
                }
                else
                {
                    _head = (_head + 1) % MaxEntries;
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

                var streamEvent = new DnsQueryStreamEvent(false, entry, _count);
                foreach (var channel in _subscribers.Values)
                {
                    channel.Writer.TryWrite(streamEvent);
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
            if (!string.IsNullOrWhiteSpace(status)
                && !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(entry.Status, status.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(protocol)
                && !string.Equals(protocol, "all", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(entry.Protocol, protocol.Trim(), StringComparison.OrdinalIgnoreCase))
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

            lock (_lock)
            {
                var matches = new List<DnsQueryLogEntryDto>(Math.Min(clampedLimit, _count));

                for (var i = _count - 1; i >= 0; i--)
                {
                    var index = (_head + i) % MaxEntries;
                    var entry = _buffer[index];

                    if (afterId.HasValue && entry.Id <= afterId.Value)
                    {
                        break;
                    }

                    if (!MatchesFilter(entry, status, protocol, search))
                    {
                        continue;
                    }

                    matches.Add(entry);
                    if (matches.Count >= clampedLimit)
                    {
                        break;
                    }
                }

                var avgMs = _count > 0 ? Math.Round(_elapsedSumMs / _count, 2) : 0;

                return new DnsQueryLogsResponseDto(
                    Capacity: MaxEntries,
                    TotalCount: _count,
                    LatestId: _nextId,
                    TotalQueries: _totalLogged,
                    BlockedQueries: _blockedLogged,
                    CachedQueries: _cachedLogged,
                    AvgElapsedMs: avgMs,
                    Entries: matches);
            }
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

        public sealed record DnsQueryStreamEvent(bool Cleared, DnsQueryLogEntryDto? Entry, int TotalCount);
    }
}
