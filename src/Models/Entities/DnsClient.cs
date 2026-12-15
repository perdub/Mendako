namespace Mendako.Models
{
    public class DnsClientProfile : Item
    {
        public string Name { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        public bool Enabled { get; set; } = true;

        public bool AllowSniProxyAccess { get; set; } = true;

        public string TokensJson { get; set; } = "[]";

        public string DomainsJson { get; set; } = "[]";

        public string AllowedCidrsJson { get; set; } = "[]";

        public string TagsJson { get; set; } = "[]";
    }
}
