using System.Threading.Channels;
using Mendako.DTOs;

namespace Mendako.Services
{
    public sealed class InMemoryLogStore
    {
        public const int MaxEntries = 32_768;
        public const int MinCapacity = 512;
        public const int MaxCapacity = 262_144;
        public const string CapacitySettingKey = "system_log_buffer_size";

        private LogEntryDto[] _buffer = new LogEntryDto[MaxEntries];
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

                var next = new LogEntryDto[target];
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
        private readonly Dictionary<long, Channel<LogStreamEvent>> _subscribers = [];
        private long _nextSubscriberId;
        private int _head;
        private int _count;
        private long _nextId;

        public void Add(LogLevel level, string category, int eventId, string message, Exception? exception)
        {
            lock (_lock)
            {
                var id = ++_nextId;
                var entry = new LogEntryDto(
                    Id: id,
                    TimestampUtc: DateTime.UtcNow,
                    Level: level.ToString(),
                    Category: category,
                    EventId: eventId,
                    Message: message,
                    Exception: exception?.ToString());

                var writeIndex = (_head + _count) % _capacity;
                _buffer[writeIndex] = entry;

                if (_count < _capacity)
                {
                    _count++;
                }
                else
                {
                    _head = (_head + 1) % _capacity;
                }

                var streamEvent = new LogStreamEvent(false, entry, _count);
                foreach (var channel in _subscribers.Values)
                {
                    channel.Writer.TryWrite(streamEvent);
                }
            }
        }

        public (long SubscriptionId, ChannelReader<LogStreamEvent> Reader) Subscribe()
        {
            var channel = Channel.CreateBounded<LogStreamEvent>(new BoundedChannelOptions(2048)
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

        public static bool MatchesFilter(LogEntryDto entry, LogLevel? minLevel, string? search)
        {
            if (minLevel.HasValue && ParseLevel(entry.Level) < minLevel.Value)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(search) && !MatchesSearch(entry, search.Trim()))
            {
                return false;
            }

            return true;
        }

        public LogsResponseDto Query(
            int limit = 500,
            LogLevel? minLevel = null,
            string? search = null,
            long? afterId = null)
        {
            var clampedLimit = Math.Clamp(limit, 1, MaxEntries);
            var hasSearch = !string.IsNullOrWhiteSpace(search);
            var needle = search?.Trim() ?? string.Empty;

            lock (_lock)
            {
                var matches = new List<LogEntryDto>(Math.Min(clampedLimit, _count));

                for (var i = _count - 1; i >= 0; i--)
                {
                    var index = (_head + i) % _capacity;
                    var entry = _buffer[index];

                    if (afterId.HasValue && entry.Id <= afterId.Value)
                    {
                        break;
                    }

                    if (minLevel.HasValue && ParseLevel(entry.Level) < minLevel.Value)
                    {
                        continue;
                    }

                    if (hasSearch && !MatchesSearch(entry, needle))
                    {
                        continue;
                    }

                    matches.Add(entry);
                    if (matches.Count >= clampedLimit)
                    {
                        break;
                    }
                }

                matches.Reverse();

                return new LogsResponseDto(
                    Capacity: _capacity,
                    TotalCount: _count,
                    LatestId: _nextId,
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

                var clearedEvent = new LogStreamEvent(true, null, 0);
                foreach (var channel in _subscribers.Values)
                {
                    channel.Writer.TryWrite(clearedEvent);
                }
            }
        }

        private static LogLevel ParseLevel(string level)
        {
            return Enum.TryParse<LogLevel>(level, ignoreCase: true, out var parsed)
                ? parsed
                : LogLevel.Information;
        }

        private static bool MatchesSearch(LogEntryDto entry, string needle)
        {
            return entry.Message.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.Category.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || (entry.Exception is not null && entry.Exception.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }

        public sealed record LogStreamEvent(bool Cleared, LogEntryDto? Entry, int TotalCount);
    }
}
