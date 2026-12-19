namespace Mendako.Models
{
    /// <summary>
    /// Virtual IPv4/IPv6 address list supporting single IPs, CIDRs, ranges,
    /// external URLs, nested list includes (<c>@ListName</c>), and exclusions (<c>!</c>).
    /// </summary>
    public class IpList : ManagedListBase
    {
        public string UrlsJson { get; set; } = "[]";

        public string EntriesJson { get; set; } = "[]";

        public string ExcludeEntriesJson { get; set; } = "[]";

        public string ReferencedListIdsJson { get; set; } = "[]";

        public int LastEntryCount { get; set; }
    }
}
