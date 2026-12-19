namespace Mendako.Models
{
    public class DomainList : ManagedListBase
    {
        public bool MatchSubdomains { get; set; } = true;

        public string UrlsJson { get; set; } = "[]";

        public string DomainsJson { get; set; } = "[]";

        public string ExcludeDomainsJson { get; set; } = "[]";

        public string ReferencedListIdsJson { get; set; } = "[]";

        public int LastDomainCount { get; set; }
    }
}
