using Mendako.DTOs;

namespace Mendako.Services
{
    public sealed class InMemoryLogStore
    {
        public const int MaxEntries = 32_768;

        private readonly LogEntryDto[] _buffer = new LogEntryDto[MaxEntries];
        private readonly Lock _lock = new();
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

                var writeIndex = (_head + _count) % MaxEntries;
                _buffer[writeIndex] = entry;

                if (_count < MaxEntries)
                {
                    _count++;
                }
                else
                {
                    _head = (_head + 1) % MaxEntries;
                }
            }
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
                    var index = (_head + i) % MaxEntries;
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
                    Capacity: MaxEntries,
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
    }
}
