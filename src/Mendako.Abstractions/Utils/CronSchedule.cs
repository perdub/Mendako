namespace Mendako.Utils
{
    /// <summary>
    /// Minimal zero-dependency parser and next-occurrence calculator for standard 5-field UTC cron expressions:
    /// <c>minute hour day-of-month month day-of-week</c>.
    /// Supports <c>*</c>, <c>*/step</c>, single values, <c>a-b</c> ranges, <c>a-b/step</c>, and comma-separated lists.
    /// </summary>
    public sealed class CronSchedule
    {
        private readonly bool[] _minutes;
        private readonly bool[] _hours;
        private readonly bool[] _daysOfMonth;
        private readonly bool[] _months;
        private readonly bool[] _daysOfWeek;
        private readonly bool _domWildcard;
        private readonly bool _dowWildcard;

        public string Expression { get; }

        private CronSchedule(
            string expression,
            bool[] minutes,
            bool[] hours,
            bool[] daysOfMonth,
            bool[] months,
            bool[] daysOfWeek,
            bool domWildcard,
            bool dowWildcard)
        {
            Expression = expression;
            _minutes = minutes;
            _hours = hours;
            _daysOfMonth = daysOfMonth;
            _months = months;
            _daysOfWeek = daysOfWeek;
            _domWildcard = domWildcard;
            _dowWildcard = dowWildcard;
        }

        public static bool TryParse(string? expression, out CronSchedule? schedule, out string? error)
        {
            schedule = null;
            error = null;

            if (string.IsNullOrWhiteSpace(expression))
            {
                error = "Cron expression is required.";
                return false;
            }

            var trimmed = expression.Trim();
            var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 5)
            {
                error = "Cron expression must have exactly 5 fields: minute hour day-of-month month day-of-week.";
                return false;
            }

            if (!TryParseField(parts[0], 0, 59, out var minutes, out _, out var err0)) { error = $"Minute: {err0}"; return false; }
            if (!TryParseField(parts[1], 0, 23, out var hours, out _, out var err1)) { error = $"Hour: {err1}"; return false; }
            if (!TryParseField(parts[2], 1, 31, out var dom, out var domWild, out var err2)) { error = $"Day-of-month: {err2}"; return false; }
            if (!TryParseField(parts[3], 1, 12, out var months, out _, out var err3)) { error = $"Month: {err3}"; return false; }
            if (!TryParseField(parts[4], 0, 7, out var dowRaw, out var dowWild, out var err4)) { error = $"Day-of-week: {err4}"; return false; }

            var dow = new bool[7];
            for (var i = 0; i < 7; i++)
            {
                dow[i] = dowRaw[i];
            }

            if (dowRaw[7])
            {
                dow[0] = true; // 7 is Sunday alias
            }

            schedule = new CronSchedule(trimmed, minutes, hours, dom, months, dow, domWild, dowWild);
            return true;
        }

        public DateTime? GetNextOccurrenceUtc(DateTime afterUtc)
        {
            var start = afterUtc.Kind == DateTimeKind.Utc ? afterUtc : afterUtc.ToUniversalTime();
            // Advance to next whole minute
            var candidate = new DateTime(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0, DateTimeKind.Utc)
                .AddMinutes(1);
            var limit = candidate.AddYears(4);

            while (candidate <= limit)
            {
                if (!_months[candidate.Month])
                {
                    candidate = new DateTime(candidate.Year, candidate.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
                    continue;
                }

                if (!MatchesDay(candidate))
                {
                    candidate = new DateTime(candidate.Year, candidate.Month, candidate.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(1);
                    continue;
                }

                if (!_hours[candidate.Hour])
                {
                    candidate = new DateTime(candidate.Year, candidate.Month, candidate.Day, candidate.Hour, 0, 0, DateTimeKind.Utc).AddHours(1);
                    continue;
                }

                if (!_minutes[candidate.Minute])
                {
                    candidate = candidate.AddMinutes(1);
                    continue;
                }

                return candidate;
            }

            return null;
        }

        private bool MatchesDay(DateTime dt)
        {
            var domMatch = _daysOfMonth[dt.Day];
            var dowMatch = _daysOfWeek[(int)dt.DayOfWeek];

            if (_domWildcard && _dowWildcard) return true;
            if (_domWildcard) return dowMatch;
            if (_dowWildcard) return domMatch;
            return domMatch || dowMatch; // Standard cron OR semantics
        }

        private static bool TryParseField(
            string field,
            int min,
            int max,
            out bool[] allowed,
            out bool isWildcard,
            out string? error)
        {
            allowed = new bool[max + 1];
            isWildcard = field == "*";
            error = null;

            foreach (var segment in field.Split(',', StringSplitOptions.TrimEntries))
            {
                if (segment.Length == 0)
                {
                    error = "Empty segment.";
                    return false;
                }

                var step = 1;
                var rangePart = segment;
                var slashIdx = segment.IndexOf('/');
                if (slashIdx >= 0)
                {
                    rangePart = segment[..slashIdx];
                    if (!int.TryParse(segment[(slashIdx + 1)..], out step) || step <= 0)
                    {
                        error = $"Invalid step '{segment}'.";
                        return false;
                    }
                }

                int start;
                int end;
                if (rangePart == "*")
                {
                    start = min;
                    end = max;
                }
                else
                {
                    var dashIdx = rangePart.IndexOf('-');
                    if (dashIdx >= 0)
                    {
                        if (!int.TryParse(rangePart[..dashIdx], out start)
                            || !int.TryParse(rangePart[(dashIdx + 1)..], out end)
                            || start < min || end > max || start > end)
                        {
                            error = $"Invalid range '{segment}' (allowed {min}-{max}).";
                            return false;
                        }
                    }
                    else
                    {
                        if (!int.TryParse(rangePart, out start) || start < min || start > max)
                        {
                            error = $"Invalid value '{segment}' (allowed {min}-{max}).";
                            return false;
                        }

                        end = slashIdx >= 0 ? max : start;
                    }
                }

                for (var v = start; v <= end; v += step)
                {
                    allowed[v] = true;
                }
            }

            return true;
        }
    }
}
