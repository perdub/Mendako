namespace Mendako.Models
{
    public class DomainList : Item
    {
        public string Name { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        public bool Enabled { get; set; } = true;

        public bool MatchSubdomains { get; set; } = true;

        public int RefreshIntervalHours { get; set; } = 4;

        public bool AutoRefreshEnabled { get; set; } = true;

        public string UrlsJson { get; set; } = "[]";

        public string DomainsJson { get; set; } = "[]";

        public string ExcludeDomainsJson { get; set; } = "[]";

        public string ReferencedListIdsJson { get; set; } = "[]";

        public string RawContent { get; set; } = string.Empty;

        public int LastDomainCount { get; set; }

        public DateTime? LastRefreshedAtUtc { get; set; }

        public string? LastError { get; set; }
    }
}
