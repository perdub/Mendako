using System.Text.Json;
using Mendako.DTOs;
using Mendako.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AppContext = Mendako.AppContext;

namespace tests.Services
{
    public class IngressConfigTests
    {
        [Fact]
        public async Task IngressRepository_PersistsRoutesTunnelsAndSerializesNativeJson()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-ingress-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddScoped<IngressRepository>();

                using var sp = services.BuildServiceProvider();
                await using var scope = sp.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                await db.Database.MigrateAsync();

                var repo = scope.ServiceProvider.GetRequiredService<IngressRepository>();

                var defaults = await repo.GetSettingsAsync();
                Assert.Equal("kestrel", defaults.DefaultPolicy);
                Assert.Equal("kestrel", defaults.EmptySniAction);
                Assert.Equal("[::]:80", defaults.HttpListen);
                Assert.Equal("[::]:443", defaults.TlsListen);
                Assert.Equal("[::]:443", defaults.QuicListen);

                await repo.UpdateSettingsAsync(new UpdateIngressSettingsRequest(
                    Enabled: true,
                    HttpListen: "0.0.0.0:80",
                    TlsListen: "0.0.0.0:443",
                    QuicListen: "0.0.0.0:443",
                    EmptySniAction: "drop",
                    EmptySniTarget: null,
                    DefaultPolicy: "dynamic_sni",
                    DefaultTarget: null,
                    ResolverMode: "cloudflare_dot",
                    ResolverServers: null,
                    ResolverIpv6: true,
                    HandshakeTimeoutMs: 2500,
                    AltTlsListen: "0.0.0.0:23443",
                    AltQuicListen: "0.0.0.0:23443",
                    DefaultDynamicRequireAuth: true,
                    Ipv4Subnet: "198.51.100.0/24",
                    Ipv4HmacAuth: false,
                    Ipv6HmacPrefix: "2a12:bec4:1bb0:dfc::/64",
                    Ipv6IidTopFixedBits: 8,
                    Ipv6IidTopFixedValue: "67",
                    Ipv6IidBottomFixedBits: 8,
                    Ipv6IidBottomFixedValue: "67",
                    Ipv6HmacSecret: "test-secret",
                    Ipv6WindowSecs: 3600,
                    Ipv4CgnatPrefixLen: 24,
                    SlidingExtendSecs: 300,
                    MaxAllowedEntries: 65536,
                    AltPortGrantsAuth: false));

                await repo.CreateRouteAsync(new UpsertSniRouteRequest(
                    Name: "NPM",
                    Enabled: true,
                    Priority: 10,
                    Pattern: ".tranny.eu.cc",
                    Protocols: ["tls", "quic"],
                    Target: "[2a12:bec4:1bb0:dfc::2]:443",
                    Mode: "direct",
                    ProxyProtocol: "none",
                    OutboundBind: null,
                    RequireAuth: false));

                var listEntity = new Mendako.Models.DomainList
                {
                    Name = "ProxyList",
                    Enabled = true,
                    MatchSubdomains = true,
                    DomainsJson = JsonSerializer.Serialize(new[] { "youtube.com" }),
                    ExcludeDomainsJson = JsonSerializer.Serialize(new[] { "studio.youtube.com" }),
                };
                await db.DomainLists.AddAsync(listEntity);
                await db.SaveChangesAsync();

                await repo.CreateRouteAsync(new UpsertSniRouteRequest(
                    Name: "Video List Route",
                    Enabled: true,
                    Priority: 15,
                    Pattern: "",
                    Protocols: ["tls", "quic"],
                    Target: "127.0.0.1:9050",
                    Mode: "socks5",
                    ProxyProtocol: "none",
                    OutboundBind: null,
                    DomainListId: listEntity.Id));

                await repo.CreateTunnelAsync(new UpsertNetworkTunnelRequest(
                    Name: "Brawl Stars",
                    Enabled: true,
                    Protocol: "both",
                    ListenAddress: "0.0.0.0",
                    ListenPort: 9339,
                    Target: "game.brawlstarsgame.com:9339",
                    OutboundBind: "64.188.70.237",
                    ProxyProtocol: "none"));

                var json = await repo.BuildNativeConfigJsonAsync(
                    "127.0.0.1:5080",
                    "127.0.0.1:5443",
                    "/tmp/mendako-kestrel.sock",
                    isDebug: false);

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                Assert.Equal("cloudflare_dot", root.GetProperty("dns_resolver").GetProperty("mode").GetString());
                var expectedKestrelHttp = OperatingSystem.IsWindows()
                    ? "127.0.0.1:5080"
                    : "unix:/tmp/mendako-kestrel.sock";
                Assert.Equal(expectedKestrelHttp, root.GetProperty("listeners").GetProperty("kestrel_http").GetString());
                Assert.Equal("127.0.0.1:5443", root.GetProperty("listeners").GetProperty("kestrel_https").GetString());
                Assert.Equal(".tranny.eu.cc", root.GetProperty("sni_routes")[0].GetProperty("pattern").GetString());
                Assert.False(root.GetProperty("sni_routes")[0].GetProperty("require_auth").GetBoolean());
                Assert.Equal(listEntity.Id.ToString(), root.GetProperty("sni_routes")[1].GetProperty("domain_list_id").GetString());
                var exportedList = root.GetProperty("domain_lists").GetProperty(listEntity.Id.ToString());
                Assert.Contains("youtube.com", exportedList.GetProperty("suffixes").EnumerateArray().Select(e => e.GetString()));
                Assert.Contains("studio.youtube.com", exportedList.GetProperty("exc_suffixes").EnumerateArray().Select(e => e.GetString()));
                Assert.Equal("0.0.0.0:23443", root.GetProperty("listeners").GetProperty("alt_tls_listen").GetString());
                Assert.Equal("v2", root.GetProperty("listeners").GetProperty("kestrel_proxy_protocol").GetString());
                Assert.Equal("198.51.100.0/24", root.GetProperty("auth").GetProperty("ipv4_subnet").GetString());
                Assert.Equal("67", root.GetProperty("auth").GetProperty("ipv6_iid_top_fixed_value").GetString());
                Assert.Equal(24, root.GetProperty("auth").GetProperty("ipv4_cgnat_prefix_len").GetInt32());
                Assert.Equal("0.0.0.0:9339", root.GetProperty("raw_forwards")[0].GetProperty("listen").GetString());
                Assert.Equal("64.188.70.237", root.GetProperty("raw_forwards")[0].GetProperty("outbound_bind").GetString());
                Assert.True(root.TryGetProperty("blocked_origin_ips", out var blockedProp));
                Assert.Equal(JsonValueKind.Array, blockedProp.ValueKind);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
        }

        [Fact]
        public async Task DnsHttpsRecordNode_GeneratesHttpsServiceBindingAndAddressRecords()
        {
            var node = new Mendako.Scripts.Default.Dns.DnsHttpsRecordNode
            {
                UseIngressProxyTargets = false,
                AltPortOverride = 23443,
                AlpnProtocols = ["h2", "h3"],
                ManualIpv4Hints = ["203.0.113.10"],
                ManualIpv6Hints = ["2a12:bec4:1bb0:dfc:6700::67"],
                TtlSeconds = 120,
            };

            var q = new ARSoft.Tools.Net.Dns.DnsMessage();
            q.Questions.Add(new ARSoft.Tools.Net.Dns.DnsQuestion(
                ARSoft.Tools.Net.DomainName.Parse("ChatGPT.com"),
                ARSoft.Tools.Net.Dns.RecordType.Https,
                ARSoft.Tools.Net.Dns.RecordClass.INet));

            var ctx = new Mendako.Dns.DnsContext
            {
                Request = q,
            };

            await node.Process(ctx);
            Mendako.Dns.DnsRecordHelper.RestoreQuestionCasing(ctx.Request, ctx.Response);
            Assert.NotNull(ctx.Response);
            var https = Assert.IsType<ARSoft.Tools.Net.Dns.HttpsRecord>(Assert.Single(ctx.Response.AnswerRecords));
            Assert.Equal("ChatGPT.com", https.Name.ToString().TrimEnd('.'));
            Assert.Equal((ushort)1, https.Priority);
            Assert.Equal((ushort)23443, ((ARSoft.Tools.Net.Dns.PortServiceBindingParameter)https.Parameters[ARSoft.Tools.Net.Dns.ServiceBindingParameterKey.Port]).Port);
            var v4Param = Assert.IsType<ARSoft.Tools.Net.Dns.UnknownServiceBindingParameter>(https.Parameters[ARSoft.Tools.Net.Dns.ServiceBindingParameterKey.IPv4Hint]);
            Assert.Equal(System.Net.IPAddress.Parse("203.0.113.10").GetAddressBytes(), v4Param.ValueData);
            var v6Param = Assert.IsType<ARSoft.Tools.Net.Dns.UnknownServiceBindingParameter>(https.Parameters[ARSoft.Tools.Net.Dns.ServiceBindingParameterKey.IPv6Hint]);
            Assert.Equal(System.Net.IPAddress.Parse("2a12:bec4:1bb0:dfc:6700::67").GetAddressBytes(), v6Param.ValueData);

            var qA = new ARSoft.Tools.Net.Dns.DnsMessage();
            qA.Questions.Add(new ARSoft.Tools.Net.Dns.DnsQuestion(
                ARSoft.Tools.Net.DomainName.Parse("ChatGPT.com"),
                ARSoft.Tools.Net.Dns.RecordType.A,
                ARSoft.Tools.Net.Dns.RecordClass.INet));
            var ctxA = new Mendako.Dns.DnsContext { Request = qA };
            await node.Process(ctxA);
            var aRec = Assert.IsType<ARSoft.Tools.Net.Dns.ARecord>(Assert.Single(ctxA.Response.AnswerRecords));
            Assert.Equal("203.0.113.10", aRec.Address.ToString());

            var qAaaa = new ARSoft.Tools.Net.Dns.DnsMessage();
            qAaaa.Questions.Add(new ARSoft.Tools.Net.Dns.DnsQuestion(
                ARSoft.Tools.Net.DomainName.Parse("ChatGPT.com"),
                ARSoft.Tools.Net.Dns.RecordType.Aaaa,
                ARSoft.Tools.Net.Dns.RecordClass.INet));
            var ctxAaaa = new Mendako.Dns.DnsContext { Request = qAaaa };
            await node.Process(ctxAaaa);
            var aaaaRec = Assert.IsType<ARSoft.Tools.Net.Dns.AaaaRecord>(Assert.Single(ctxAaaa.Response.AnswerRecords));
            Assert.Equal("2a12:bec4:1bb0:dfc:6700::67", aaaaRec.Address.ToString());
        }

        [Fact]
        public void ComputeNarrowedAnyIpPrefix_NarrowsSlash64ByTopFixedBits()
        {
            var settings = new IngressSettingsDto(
                Enabled: true,
                HttpListen: "[::]:80",
                TlsListen: "[::]:443",
                QuicListen: "[::]:443",
                EmptySniAction: "kestrel",
                EmptySniTarget: null,
                DefaultPolicy: "kestrel",
                DefaultTarget: null,
                ResolverMode: "cloudflare_dot",
                ResolverServers: [],
                ResolverIpv6: true,
                HandshakeTimeoutMs: 3000,
                AltTlsListen: null,
                AltQuicListen: null,
                DefaultDynamicRequireAuth: true,
                Ipv4Subnet: null,
                Ipv4HmacAuth: false,
                Ipv6HmacPrefix: "2a12:bec4:1de0:408::/64",
                Ipv6IidTopFixedBits: 8,
                Ipv6IidTopFixedValue: "67",
                Ipv6IidBottomFixedBits: 8,
                Ipv6IidBottomFixedValue: "67",
                Ipv6HmacSecret: "sec",
                Ipv6WindowSecs: 3600,
                Ipv4CgnatPrefixLen: 32,
                SlidingExtendSecs: 300,
                MaxAllowedEntries: 65536,
                AltPortGrantsAuth: false);

            var narrowed = Mendako.Services.Ingress.ProxyEdgeHostedService.ComputeNarrowedAnyIpPrefix(settings);
            Assert.Equal("2a12:bec4:1de0:408:6700::/72", narrowed);
        }

        [Fact]
        public async Task IngressRepository_MitmSettingsAndCaReissueWorkAndSerializeSchemaV2()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-ingress-mitm-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddScoped<IngressRepository>();

                using var sp = services.BuildServiceProvider();
                await using var scope = sp.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                await db.Database.MigrateAsync();

                var repo = scope.ServiceProvider.GetRequiredService<IngressRepository>();

                // Safe defaults
                var defaults = await repo.GetSettingsAsync();
                Assert.False(defaults.MitmEnabled);
                Assert.Equal("ecdsa_p256", defaults.MitmLeafKeyAlgorithm);
                Assert.Equal("tls12", defaults.MitmMinTlsVersion);
                Assert.True(defaults.MitmEnablePostQuantumKex);
                Assert.Equal("default", defaults.MitmEgressBrowserProfile);
                Assert.Equal(14, defaults.MitmLeafTtlDays);
                Assert.Equal(4096, defaults.MitmLeafCacheCapacity);
                Assert.Null(defaults.MitmMirrorDomainSuffix);

                var initialCa = await repo.GetCaInfoAsync();
                Assert.False(initialCa.HasCa);
                Assert.Null(await repo.GetCaPemPairAsync());

                // Update with clamping / normalization
                var updated = await repo.UpdateSettingsAsync(new UpdateIngressSettingsRequest(
                    Enabled: true,
                    HttpListen: "[::]:80",
                    TlsListen: "[::]:443",
                    QuicListen: "[::]:443",
                    EmptySniAction: "kestrel",
                    EmptySniTarget: null,
                    DefaultPolicy: "kestrel",
                    DefaultTarget: null,
                    ResolverMode: "cloudflare_dot",
                    ResolverServers: null,
                    ResolverIpv6: true,
                    MitmEnabled: true,
                    MitmLeafKeyAlgorithm: "rsa_2048",
                    MitmMinTlsVersion: "tls13",
                    MitmEnablePostQuantumKex: false,
                    MitmEgressBrowserProfile: "firefox",
                    MitmLeafTtlDays: 99,
                    MitmLeafCacheCapacity: 10,
                    MitmMirrorDomainSuffix: ".mirror.example"));

                Assert.True(updated.MitmEnabled);
                Assert.Equal("rsa_2048", updated.MitmLeafKeyAlgorithm);
                Assert.Equal("tls13", updated.MitmMinTlsVersion);
                Assert.False(updated.MitmEnablePostQuantumKex);
                Assert.Equal("firefox", updated.MitmEgressBrowserProfile);
                Assert.Equal(30, updated.MitmLeafTtlDays);
                Assert.Equal(64, updated.MitmLeafCacheCapacity);
                Assert.Equal(".mirror.example", updated.MitmMirrorDomainSuffix);

                // Route with terminate mode
                var route = await repo.CreateRouteAsync(new UpsertSniRouteRequest(
                    Name: "MITM Route",
                    Enabled: true,
                    Priority: 5,
                    Pattern: "example.com",
                    Protocols: ["tls"],
                    Target: "127.0.0.1:8443",
                    Mode: "terminate",
                    ProxyProtocol: "none",
                    OutboundBind: null));
                Assert.Equal("terminate", route.Mode);

                // Native config before CA generated omits ca_cert_pem/ca_key_pem
                var jsonBefore = await repo.BuildNativeConfigJsonAsync("127.0.0.1:5080", "127.0.0.1:5443", null, false);
                using (var doc = JsonDocument.Parse(jsonBefore))
                {
                    var root = doc.RootElement;
                    Assert.Equal(2, root.GetProperty("schema_version").GetInt32());
                    var mitm = root.GetProperty("mitm");
                    Assert.True(mitm.GetProperty("enabled").GetBoolean());
                    Assert.Equal("rsa_2048", mitm.GetProperty("leaf_key_algorithm").GetString());
                    Assert.Equal("tls13", mitm.GetProperty("min_tls_version").GetString());
                    Assert.False(mitm.GetProperty("enable_post_quantum_kex").GetBoolean());
                    Assert.Equal("firefox", mitm.GetProperty("egress_browser_profile").GetString());
                    Assert.Equal(30, mitm.GetProperty("leaf_ttl_days").GetInt32());
                    Assert.Equal(64, mitm.GetProperty("leaf_cache_capacity").GetInt32());
                    Assert.Equal(".mirror.example", mitm.GetProperty("mirror_domain_suffix").GetString());
                    Assert.False(mitm.TryGetProperty("ca_cert_pem", out _));
                    Assert.False(mitm.TryGetProperty("ca_key_pem", out _));
                }

                // Reissue CA for all supported algorithms
                foreach (var alg in new[] { "ecdsa_p256", "ecdsa_p384", "rsa_2048" })
                {
                    var info = await repo.ReissueCaAsync(alg, $"Mendako Test CA {alg}", 365);
                    Assert.True(info.HasCa);
                    Assert.Equal(alg, info.Algorithm);
                    Assert.Contains($"Mendako Test CA {alg}", info.Subject);
                    Assert.False(string.IsNullOrWhiteSpace(info.FingerprintSha256));
                    Assert.NotNull(info.NotBeforeUtc);
                    Assert.NotNull(info.NotAfterUtc);

                    var pair = await repo.GetCaPemPairAsync();
                    Assert.NotNull(pair);
                    Assert.Contains("BEGIN CERTIFICATE", pair.Value.CertPem);
                    Assert.Contains("BEGIN PRIVATE KEY", pair.Value.KeyPem);

                    using var loaded = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(pair.Value.CertPem);
                    var bc = loaded.Extensions.OfType<System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension>().Single();
                    Assert.True(bc.CertificateAuthority);
                    Assert.True(bc.HasPathLengthConstraint);
                    Assert.Equal(0, bc.PathLengthConstraint);
                    var ku = loaded.Extensions.OfType<System.Security.Cryptography.X509Certificates.X509KeyUsageExtension>().Single();
                    Assert.True(ku.KeyUsages.HasFlag(System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyCertSign));
                    Assert.True(ku.KeyUsages.HasFlag(System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.CrlSign));
                }

                // Native config after CA generated includes PEM pair
                var jsonAfter = await repo.BuildNativeConfigJsonAsync("127.0.0.1:5080", "127.0.0.1:5443", null, false);
                using (var doc = JsonDocument.Parse(jsonAfter))
                {
                    var mitm = doc.RootElement.GetProperty("mitm");
                    Assert.Contains("BEGIN CERTIFICATE", mitm.GetProperty("ca_cert_pem").GetString());
                    Assert.Contains("BEGIN PRIVATE KEY", mitm.GetProperty("ca_key_pem").GetString());
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
        }

        [Fact]
        public async Task IngressRepository_ProxyRulesJsAssetsAndRotoScriptsCrudValidateAndSerialize()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-ingress-stage4-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddScoped<IngressRepository>();

                using var sp = services.BuildServiceProvider();
                await using var scope = sp.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                await db.Database.MigrateAsync();

                var repo = scope.ServiceProvider.GetRequiredService<IngressRepository>();

                // --- Validation ---
                await Assert.ThrowsAsync<ArgumentException>(() => repo.UpsertProxyRuleAsync(null, new UpsertProxyRuleRequest(
                    Name: "Bad Host Regex",
                    HostPattern: "[unclosed")));
                await Assert.ThrowsAsync<ArgumentException>(() => repo.UpsertProxyRuleAsync(null, new UpsertProxyRuleRequest(
                    Name: "Empty Host Regex",
                    HostPattern: "  ")));
                await Assert.ThrowsAsync<ArgumentException>(() => repo.UpsertProxyRuleAsync(null, new UpsertProxyRuleRequest(
                    Name: "Bad Path Regex",
                    HostPattern: "example\\.com",
                    PathPattern: "(unclosed")));
                await Assert.ThrowsAsync<ArgumentException>(() => repo.UpsertJsAssetAsync(null, new UpsertProxyJsAssetRequest(
                    Slug: "!!!",
                    Name: "Invalid Slug")));
                await Assert.ThrowsAsync<ArgumentException>(() => repo.UpsertRotoScriptAsync(null, new UpsertRotoScriptRequest(
                    Name: "Bad Roto Regex",
                    HostPattern: "*invalid")));

                // --- JS Assets CRUD + slug normalization + uniqueness ---
                var asset1 = await repo.UpsertJsAssetAsync(null, new UpsertProxyJsAssetRequest(
                    Slug: "My_Custom Script! 01",
                    Name: "Custom Helper",
                    Enabled: true,
                    Content: "console.log('hi');"));
                Assert.Equal("my-custom-script-01", asset1.Slug);
                Assert.Equal("application/javascript; charset=utf-8", asset1.ContentType);
                Assert.Equal("public, max-age=300", asset1.CacheControl);

                await Assert.ThrowsAsync<ArgumentException>(() => repo.UpsertJsAssetAsync(null, new UpsertProxyJsAssetRequest(
                    Slug: "my-custom-script-01",
                    Name: "Duplicate Slug")));

                var asset1Updated = await repo.UpsertJsAssetAsync(asset1.Id, new UpsertProxyJsAssetRequest(
                    Slug: "MY-CUSTOM-SCRIPT-01",
                    Name: "Custom Helper v2",
                    Enabled: true,
                    Content: "console.log('v2');",
                    CacheControl: "no-store"));
                Assert.Equal(asset1.Id, asset1Updated.Id);
                Assert.Equal("Custom Helper v2", asset1Updated.Name);
                Assert.Equal("no-store", asset1Updated.CacheControl);

                var assetTemp = await repo.UpsertJsAssetAsync(null, new UpsertProxyJsAssetRequest(
                    Slug: "temp-js",
                    Name: "Temp"));
                await repo.DeleteJsAssetAsync(assetTemp.Id);
                await Assert.ThrowsAsync<KeyNotFoundException>(() => repo.DeleteJsAssetAsync(assetTemp.Id));

                // --- Proxy Rules CRUD + priority ordering ---
                var ruleLow = await repo.UpsertProxyRuleAsync(null, new UpsertProxyRuleRequest(
                    Name: "Inject Helper",
                    Enabled: true,
                    Priority: 20,
                    HostPattern: ".*\\.example\\.com$",
                    PathPattern: "^/app",
                    Action: "inject_js",
                    InjectJsSlugs: ["My_Custom Script! 01", "my-custom-script-01"],
                    InjectPosition: "head_start",
                    StripCsp: true,
                    SetRequestHeaders: new Dictionary<string, string> { ["X-Test"] = "1" },
                    RemoveResponseHeaders: ["Content-Security-Policy"]));
                Assert.Equal(["my-custom-script-01"], ruleLow.InjectJsSlugs);

                var ruleHigh = await repo.UpsertProxyRuleAsync(null, new UpsertProxyRuleRequest(
                    Name: "Block Ads",
                    Enabled: true,
                    Priority: 5,
                    HostPattern: "ads\\.example\\.com",
                    Action: "block",
                    BlockStatus: 403,
                    BlockBody: "blocked"));

                var rules = await repo.GetProxyRulesAsync();
                Assert.Equal(2, rules.Count);
                Assert.Equal("Block Ads", rules[0].Name);
                Assert.Equal("Inject Helper", rules[1].Name);

                var ruleTemp = await repo.UpsertProxyRuleAsync(null, new UpsertProxyRuleRequest(
                    Name: "Temp Rule",
                    HostPattern: "temp\\.example\\.com",
                    Action: "redirect",
                    RedirectUrl: "https://example.com",
                    RedirectStatus: 302));
                await repo.DeleteProxyRuleAsync(ruleTemp.Id);
                await Assert.ThrowsAsync<KeyNotFoundException>(() => repo.DeleteProxyRuleAsync(ruleTemp.Id));

                // --- Roto Scripts CRUD ---
                var script = await repo.UpsertRotoScriptAsync(null, new UpsertRotoScriptRequest(
                    Name: "Header Tagger",
                    Enabled: true,
                    Priority: 10,
                    HostPattern: "api\\.example\\.com",
                    PathPattern: "^/v1/",
                    Source: "fn on_request(ctx) { ctx }"));
                var scriptUpdated = await repo.UpsertRotoScriptAsync(script.Id, new UpsertRotoScriptRequest(
                    Name: "Header Tagger v2",
                    Enabled: true,
                    Priority: 10,
                    HostPattern: "api\\.example\\.com",
                    PathPattern: "^/v1/",
                    Source: "fn on_request(ctx) { ctx }",
                    LastCompileError: "none"));
                Assert.Equal(script.Id, scriptUpdated.Id);
                Assert.Equal("Header Tagger v2", scriptUpdated.Name);

                var scriptTemp = await repo.UpsertRotoScriptAsync(null, new UpsertRotoScriptRequest(
                    Name: "Temp Script",
                    HostPattern: ".*"));
                await repo.DeleteRotoScriptAsync(scriptTemp.Id);
                await Assert.ThrowsAsync<KeyNotFoundException>(() => repo.DeleteRotoScriptAsync(scriptTemp.Id));

                // --- Native JSON serialization ---
                var json = await repo.BuildNativeConfigJsonAsync("127.0.0.1:5080", "127.0.0.1:5443", null, false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                Assert.Equal(2, root.GetProperty("schema_version").GetInt32());

                var proxyRulesProp = root.GetProperty("proxy_rules");
                Assert.Equal(2, proxyRulesProp.GetArrayLength());
                Assert.Equal(ruleHigh.Id, proxyRulesProp[0].GetProperty("id").GetString());
                Assert.Equal("block", proxyRulesProp[0].GetProperty("action").GetString());
                Assert.Equal(403, proxyRulesProp[0].GetProperty("block_status").GetInt32());
                Assert.Equal(ruleLow.Id, proxyRulesProp[1].GetProperty("id").GetString());
                Assert.Equal("head_start", proxyRulesProp[1].GetProperty("inject_position").GetString());
                Assert.True(proxyRulesProp[1].GetProperty("strip_csp").GetBoolean());
                Assert.Equal("my-custom-script-01", proxyRulesProp[1].GetProperty("inject_js_slugs")[0].GetString());
                Assert.Equal("1", proxyRulesProp[1].GetProperty("set_request_headers").GetProperty("X-Test").GetString());

                var jsAssetsProp = root.GetProperty("js_assets");
                Assert.Single(jsAssetsProp.EnumerateArray());
                Assert.Equal("my-custom-script-01", jsAssetsProp[0].GetProperty("slug").GetString());
                Assert.Equal("application/javascript; charset=utf-8", jsAssetsProp[0].GetProperty("content_type").GetString());
                Assert.Equal("no-store", jsAssetsProp[0].GetProperty("cache_control").GetString());

                var rotoScriptsProp = root.GetProperty("roto_scripts");
                Assert.Single(rotoScriptsProp.EnumerateArray());
                Assert.Equal("api\\.example\\.com", rotoScriptsProp[0].GetProperty("host_pattern").GetString());
                Assert.Equal("^/v1/", rotoScriptsProp[0].GetProperty("path_pattern").GetString());
                Assert.Equal("Header Tagger v2", rotoScriptsProp[0].GetProperty("name").GetString());
                Assert.Equal("none", rotoScriptsProp[0].GetProperty("last_compile_error").GetString());
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
        }
    }
}
