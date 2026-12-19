namespace Mendako.Models
{
    /// <summary>
    /// Shared metadata and refresh configuration for virtual lists (domain lists, IP lists).
    /// </summary>
    public abstract class ManagedListBase : Item
    {
        public string Name { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        public bool Enabled { get; set; } = true;

        public int RefreshIntervalHours { get; set; } = 4;

        public bool AutoRefreshEnabled { get; set; } = true;

        public string RawContent { get; set; } = string.Empty;

        public DateTime? LastRefreshedAtUtc { get; set; }

        public string? LastError { get; set; }
    }
}
