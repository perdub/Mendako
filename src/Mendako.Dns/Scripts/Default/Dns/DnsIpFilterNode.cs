using System.Collections.Frozen;
using System.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Dns.Filtering;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Mendako.Services;

namespace Mendako.Scripts.Default.Dns
{
    public enum IpFilterTargetMode
    {
        ClientIp,
        AnswerIps,
        ClientOrAnswer,
    }

    [ScriptNode(
        Name = "IP / GeoIP / ASN / Spamhaus Filter",
        Category = "Filters",
        Description = "Routes DNS queries to Match or NoMatch based on IP Lists, CIDR/ranges, Country, City, ASN, Provider/Org, VPN/Proxy/Tor/Hosting flags, and Spamhaus DROP.")]
    public sealed class DnsIpFilterNode(
        GeoIpDatabaseStore? geoIpStore = null,
        SpamhausDropStore? spamhausStore = null,
        IpListStore? ipListStore = null) : DnsScript
    {
        private IpRangeSet _inlineRanges = IpRangeSet.Empty;
        private FrozenSet<uint> _asns = FrozenSet<uint>.Empty;
        private FrozenSet<string> _countries = FrozenSet<string>.Empty;
        private string[] _cities = [];
        private string[] _providers = [];

        [Property(
            Name = "IP List",
            Description = "Optional virtual IP list (IPv4/IPv6 single IPs, CIDRs, ranges, @includes, !excludes).",
            OptionSource = "IpLists",
            ShowOnNode = true,
            Live = true)]
        public string IpListName { get; set; } = string.Empty;

        [Property(
            Name = "Target Mode",
            Description = "Which IP address(es) to inspect: Client IP, resolved Answer A/AAAA IPs, or both.",
            ShowOnNode = true,
            Live = true)]
        public IpFilterTargetMode TargetMode { get; set; } = IpFilterTargetMode.ClientIp;

        [Property(
            Name = "Use Spamhaus DROP",
            Description = "Match IPs listed in the auto-updating Spamhaus DROP (IPv4 + IPv6) feeds.",
            ShowOnNode = true,
            Live = true)]
        public bool UseSpamhausDrop { get; set; } = false;

        [Property(
            Name = "CIDRs / Subnets",
            Description = "Comma or newline-separated IPv4/IPv6 CIDR ranges (e.g. 10.0.0.0/8, 2001:db8::/32).")]
        public string Cidrs { get; set; } = string.Empty;

        [Property(
            Name = "Countries (ISO)",
            Description = "Comma or newline-separated ISO country codes (e.g. RU, DE, NL, US).")]
        public string Countries { get; set; } = string.Empty;

        [Property(
            Name = "Cities (English)",
            Description = "Comma or newline-separated English city names (case-insensitive substring match).")]
        public string Cities { get; set; } = string.Empty;

        [Property(
            Name = "ASNs",
            Description = "Comma or newline-separated Autonomous System Numbers (e.g. AS13335, AS15169, 32934).")]
        public string Asns { get; set; } = string.Empty;

        [Property(
            Name = "Providers / Org",
            Description = "Comma or newline-separated substrings matched against AS organization or AS domain (e.g. Cloudflare, Hetzner, Google).")]
        public string Providers { get; set; } = string.Empty;

        [Property(Name = "Match Proxy", Description = "Match IPs flagged as proxy in GeoIP DB.")]
        public bool MatchProxy { get; set; }

        [Property(Name = "Match VPN", Description = "Match IPs flagged as VPN in GeoIP DB.")]
        public bool MatchVpn { get; set; }

        [Property(Name = "Match Tor", Description = "Match IPs flagged as Tor relay/exit in GeoIP DB.")]
        public bool MatchTor { get; set; }

        [Property(Name = "Match Hosting", Description = "Match IPs flagged as hosting/datacenter in GeoIP DB.")]
        public bool MatchHosting { get; set; }

        [Property(Name = "Match CDN", Description = "Match IPs flagged as CDN in GeoIP DB.")]
        public bool MatchCdn { get; set; }

        [Property(Name = "Match Anonymous", Description = "Match IPs flagged as anonymous in GeoIP DB.")]
        public bool MatchAnonymous { get; set; }

        [Property(
            Name = "Custom GeoIP URL",
            Description = "Optional custom MMDB URL. Leave empty to use the slim perdub/Merged-IP-Data latest release.")]
        public string DatabaseUrl { get; set; } = string.Empty;

        [Property(
            Name = "GeoIP DB",
            Description = "Status and last update time of the memory-mapped GeoIP MMDB.",
            ReadOnly = true,
            ShowOnNode = true)]
        public string GeoIpStatus => geoIpStore is null
            ? "Unavailable"
            : geoIpStore.IsLoaded
                ? geoIpStore.LastUpdatedUtc?.ToString("yyyy-MM-dd HH:mm") ?? "Loaded"
                : "Downloading...";

        [Property(
            Name = "Spamhaus DROP",
            Description = "Number of Spamhaus DROP IPv4+IPv6 prefixes currently loaded.",
            ReadOnly = true,
            ShowOnNode = true)]
        public int SpamhausPrefixes => spamhausStore?.PrefixCount ?? 0;

        [Property(Name = "Match", Description = "Branch executed when the IP matches any configured rule or Spamhaus DROP.")]
        public DnsScript? Match { get; set; }

        [Property(Name = "No Match", Description = "Branch executed when no rule matches.")]
        public DnsScript? NoMatch { get; set; }

        [NodeAction(Label = "Update GeoIP DB", Description = "Download and atomically swap the slim GeoIP MMDB.")]
        public Task UpdateGeoIpAsync(CancellationToken cancellationToken = default)
        {
            return geoIpStore is null
                ? Task.CompletedTask
                : geoIpStore.UpdateDatabaseAsync(string.IsNullOrWhiteSpace(DatabaseUrl) ? null : DatabaseUrl, cancellationToken);
        }

        [NodeAction(Label = "Update Spamhaus", Description = "Refresh Spamhaus DROP (v4 + v6) feeds immediately.")]
        public Task UpdateSpamhausAsync(CancellationToken cancellationToken = default)
        {
            return spamhausStore is null ? Task.CompletedTask : spamhausStore.UpdateAsync(cancellationToken);
        }

        public override ValueTask Init()
        {
            var rangeBuilder = new Mendako.Dns.Filtering.IpRangeSetBuilder();
            if (!string.IsNullOrWhiteSpace(Cidrs))
            {
                foreach (var token in SplitTokens(Cidrs))
                {
                    if (token.StartsWith('!'))
                    {
                        rangeBuilder.AddExclude(token[1..]);
                    }
                    else
                    {
                        rangeBuilder.AddInclude(token);
                    }
                }
            }

            var parsedAsns = new HashSet<uint>();
            if (!string.IsNullOrWhiteSpace(Asns))
            {
                foreach (var raw in SplitTokens(Asns))
                {
                    var cleaned = raw.StartsWith("AS", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw;
                    if (uint.TryParse(cleaned, out var asn) && asn > 0)
                    {
                        parsedAsns.Add(asn);
                    }
                }
            }

            var parsedCountries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(Countries))
            {
                foreach (var code in SplitTokens(Countries))
                {
                    parsedCountries.Add(code.ToUpperInvariant());
                }
            }

            _inlineRanges = rangeBuilder.Build();
            _asns = parsedAsns.ToFrozenSet();
            _countries = parsedCountries.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
            _cities = SplitLinesOrCommas(Cities);
            _providers = SplitLinesOrCommas(Providers);
            return ValueTask.CompletedTask;
        }

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var branch = IsMatched(dnsContext) ? Match : NoMatch;
            if (branch is not null)
            {
                return branch.Process(dnsContext, cancellationToken);
            }

            return Next is not null
                ? Next.Process(dnsContext, cancellationToken)
                : ValueTask.CompletedTask;
        }

        private bool IsMatched(DnsContext dnsContext)
        {
            var hasGeoRules = _asns.Count > 0
                || _countries.Count > 0
                || _cities.Length > 0
                || _providers.Length > 0
                || MatchProxy
                || MatchVpn
                || MatchTor
                || MatchHosting
                || MatchCdn
                || MatchAnonymous;

            var hasIpList = !string.IsNullOrWhiteSpace(IpListName);
            if (_inlineRanges.TotalRangeCount == 0 && !hasIpList && !UseSpamhausDrop && !hasGeoRules)
            {
                return false;
            }

            if (TargetMode is IpFilterTargetMode.ClientIp or IpFilterTargetMode.ClientOrAnswer)
            {
                var clientIp = dnsContext.RemoteEndpoint?.Address;
                if (clientIp is not null && MatchesAddress(clientIp, hasGeoRules))
                {
                    return true;
                }
            }

            if (TargetMode is IpFilterTargetMode.AnswerIps or IpFilterTargetMode.ClientOrAnswer)
            {
                var answers = dnsContext.Response?.AnswerRecords;
                if (answers is not null)
                {
                    for (var i = 0; i < answers.Count; i++)
                    {
                        var record = answers[i];
                        if (record is ARecord a && MatchesAddress(a.Address, hasGeoRules))
                        {
                            return true;
                        }

                        if (record is AaaaRecord aaaa && MatchesAddress(aaaa.Address, hasGeoRules))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private bool MatchesAddress(IPAddress address, bool hasGeoRules)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (UseSpamhausDrop && spamhausStore?.IsListed(address) == true)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(IpListName) && ipListStore?.IsMatch(IpListName, address) == true)
            {
                return true;
            }

            if (_inlineRanges.TotalRangeCount > 0 && _inlineRanges.Contains(address))
            {
                return true;
            }

            if (!hasGeoRules || geoIpStore is null)
            {
                return false;
            }

            var info = geoIpStore.Lookup(address);
            if (info is null)
            {
                return false;
            }

            if (_asns.Count > 0 && info.Asn.HasValue && _asns.Contains(info.Asn.Value))
            {
                return true;
            }

            if (_countries.Count > 0 && !string.IsNullOrEmpty(info.CountryIso) && _countries.Contains(info.CountryIso))
            {
                return true;
            }

            if (_cities.Length > 0 && !string.IsNullOrEmpty(info.CityName))
            {
                for (var i = 0; i < _cities.Length; i++)
                {
                    if (info.CityName.Contains(_cities[i], StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            if (_providers.Length > 0)
            {
                for (var i = 0; i < _providers.Length; i++)
                {
                    var p = _providers[i];
                    if ((!string.IsNullOrEmpty(info.AsOrg) && info.AsOrg.Contains(p, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(info.AsDomain) && info.AsDomain.Contains(p, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }

            return (MatchProxy && info.IsProxy)
                || (MatchVpn && info.IsVpn)
                || (MatchTor && info.IsTor)
                || (MatchHosting && info.IsHosting)
                || (MatchCdn && info.IsCdn)
                || (MatchAnonymous && info.IsAnonymous);
        }

        private static string[] SplitTokens(string value)
        {
            return value.Split([',', ';', '\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        private static string[] SplitLinesOrCommas(string value)
        {
            return string.IsNullOrWhiteSpace(value)
                ? []
                : value.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }
}
