namespace Mendako.Models
{
    /// <summary>
    /// Persisted configuration and execution telemetry for a cron-scheduled script job.
    /// </summary>
    public class ScheduledJob : Item
    {
        public string Name { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        /// <summary>
        /// Full type name of a compiled or built-in <see cref="Scripts.Interfaces.ScheduledScript"/>.
        /// </summary>
        public string ScriptName { get; set; } = string.Empty;

        /// <summary>
        /// Standard 5-field UTC cron expression (minute hour day-of-month month day-of-week).
        /// </summary>
        public string CronExpression { get; set; } = "0 */6 * * *";

        public bool Enabled { get; set; } = true;

        public int TimeoutSeconds { get; set; } = 120;

        public DateTime? LastRunAtUtc { get; set; }

        public DateTime? NextRunAtUtc { get; set; }

        public long? LastDurationMs { get; set; }

        public string? LastStatus { get; set; }

        public string? LastError { get; set; }

        public int RunCount { get; set; }
    }
}
