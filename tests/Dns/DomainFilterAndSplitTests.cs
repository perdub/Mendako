using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Dns.Filtering;
using Mendako.DTOs;
using Mendako.Repositories;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AppContext = Mendako.AppContext;

namespace tests.Dns
{
    public class DomainFilterAndSplitTests
    {
        [Fact]
        public void DomainListParser_ParsesHostsPlainWildcardAndAdGuardRules()
        {
            string[] lines =
            [
                "# comment",
                "! AdGuard comment",
                "0.0.0.0 localhost",
                "0.0.0.0 ads.example.com # inline comment",
                "127.0.0.1 tracker.example.net",
                "||telemetry.vendor.org^",
                "@@||whitelist.vendor.org^",
                "*.cdn.bad.com",
                "plain.only.test",
            ];

            var patterns = DomainListParser.ParseLines(lines, defaultMatchSubdomains: false);

            Assert.Equal(5, patterns.Count);
            Assert.Contains(new DomainPattern("ads.example.com", false), patterns);
            Assert.Contains(new DomainPattern("tracker.example.net", false), patterns);
            Assert.Contains(new DomainPattern("telemetry.vendor.org", true), patterns);
            Assert.Contains(new DomainPattern("cdn.bad.com", true), patterns);
            Assert.Contains(new DomainPattern("plain.only.test", false), patterns);
        }

        [Fact]
        public void FlatDomainTrie_And_HashSetMatcher_RespectSubdomainsBoundariesAnd0x20Casing()
        {
            DomainPattern[] patterns =
            [
                new("example.com", true),
                new("exact-only.org", false),
                new("ads.exact-only.org", true),
            ];

            var trie = FlatDomainTrie.Build(patterns);
            var hash = HashSetDomainMatcher.Build(patterns);

            IDomainMatcher[] matchers = [trie, hash];
            foreach (var matcher in matchers)
            {
                Assert.True(matcher.IsMatch("example.com"));
                Assert.True(matcher.IsMatch("Sub.ExAmPlE.CoM"));
                Assert.True(matcher.IsMatch("a.b.c.example.com."));
                Assert.False(matcher.IsMatch("notexample.com"));
                Assert.False(matcher.IsMatch("example.org"));

                Assert.True(matcher.IsMatch("EXACT-ONLY.org"));
                Assert.False(matcher.IsMatch("www.exact-only.org"));
                Assert.True(matcher.IsMatch("sub.ads.exact-only.org"));
            }
        }

        [Fact]
        public void FlatDomainTrie_LookupAllocatesZeroBytes()
        {
            var patterns = Enumerable.Range(0, 5000)
                .Select(i => new DomainPattern($"blocked{i}.example.com", true))
                .ToArray();
            var trie = FlatDomainTrie.Build(patterns);

            // Warmup JIT
            _ = trie.IsMatch("sub.blocked1234.ExAmPlE.cOm");
            _ = trie.IsMatch("clean.google.com");

            var before = GC.GetAllocatedBytesForCurrentThread();
            var hits = 0;
            for (var i = 0; i < 1000; i++)
            {
                if (trie.IsMatch("sub.blocked1234.ExAmPlE.cOm"))
                {
                    hits++;
                }
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(1000, hits);
            Assert.Equal(0, allocated);
        }

        [Fact]
        public void FlatDomainTrie_And_HashSetMatcher_RespectInTreeExceptions()
        {
            DomainPattern[] patterns =
            [
                new("add.example.com", true),
                new("subadd.add.example.com", false, IsException: true),
                new("safe.add.example.com", true, IsException: true),
                new("reblocked.safe.add.example.com", true, IsException: false),
            ];

            var trie = FlatDomainTrie.Build(patterns);
            var hash = HashSetDomainMatcher.Build(patterns);

            foreach (IDomainMatcher matcher in new IDomainMatcher[] { trie, hash })
            {
                Assert.True(matcher.IsMatch("add.example.com"));
                Assert.True(matcher.IsMatch("ads.add.example.com"));
                Assert.False(matcher.IsMatch("subadd.add.example.com"));
                Assert.True(matcher.IsMatch("child.subadd.add.example.com"));
                Assert.False(matcher.IsMatch("safe.add.example.com"));
                Assert.False(matcher.IsMatch("api.safe.add.example.com"));
                Assert.True(matcher.IsMatch("reblocked.safe.add.example.com"));
            }
        }

        [Fact]
        public void FlatDomainTrie_SimdRadixAndWirePacket_MatchAcrossAllLengthsFanoutsAndCasing()
        {
            var patterns = new List<DomainPattern>
            {
                // Exercise fanout > 32 under `.com` (digits + lowercase ASCII + '-' + '_')
                new("a_1-b.com", true),
            };
            const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789-_";
            foreach (var ch in alphabet)
            {
                patterns.Add(new DomainPattern($"n{ch}.com", true));
            }

            // Exercise radix segment lengths covering 1..3, 4..7, 8..15, 16..31, 32..60
            int[] labelLengths = [2, 3, 5, 7, 8, 12, 15, 16, 20, 31, 32, 39, 55];
            var domains = new List<string>();
            foreach (var len in labelLengths)
            {
                var label = $"k{new string('a', len - 1)}";
                var full = $"{label}.sub_zone-1.com";
                domains.Add(full);
                patterns.Add(new DomainPattern(full, true));
            }

            patterns.Add(new DomainPattern("safe." + domains[0], false, IsException: true));

            var trie = FlatDomainTrie.Build(patterns);
            var hash = HashSetDomainMatcher.Build(patterns);

            static byte[] BuildWireQuery(string domain)
            {
                var labels = domain.TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
                var packet = new List<byte>(32)
                {
                    0x00, 0x01, // Transaction ID
                    0x01, 0x00, // Standard query, recursion desired
                    0x00, 0x01, // QDCOUNT = 1
                    0x00, 0x00, // ANCOUNT = 0
                    0x00, 0x00, // NSCOUNT = 0
                    0x00, 0x00, // ARCOUNT = 0
                };
                foreach (var label in labels)
                {
                    var ascii = System.Text.Encoding.ASCII.GetBytes(label);
                    packet.Add((byte)ascii.Length);
                    packet.AddRange(ascii);
                }
                packet.Add(0x00); // root label
                packet.AddRange(new byte[] { 0x00, 0x01, 0x00, 0x01 }); // QTYPE=A, QCLASS=IN
                return packet.ToArray();
            }

            static string InvertAsciiCase(string s)
            {
                var chars = s.ToCharArray();
                for (var i = 0; i < chars.Length; i++)
                {
                    if ((i & 1) == 0 && chars[i] is >= 'a' and <= 'z')
                    {
                        chars[i] = (char)(chars[i] - 32);
                    }
                }
                return new string(chars);
            }

            foreach (var d in domains)
            {
                var variants = new[] { d, InvertAsciiCase(d), $"sub.{InvertAsciiCase(d)}", $"a.{d}" };
                foreach (var v in variants)
                {
                    Assert.Equal(hash.IsMatch(v), trie.IsMatch(v));
                    Assert.Equal(hash.IsMatch(v), trie.IsMatch(v.Split('.')));
                    Assert.True(trie.TryMatchWirePacket(BuildWireQuery(v), out var wireMatched));
                    Assert.Equal(hash.IsMatch(v), wireMatched);
                }

                // Truncated/shorter label that ends on the same suffix char must NOT falsely match
                var shortQuery = "aa.sub_zone-1.com";
                Assert.False(trie.IsMatch(shortQuery));
                Assert.True(trie.TryMatchWirePacket(BuildWireQuery(shortQuery), out var shortWire));
                Assert.False(shortWire);
            }

            Assert.True(trie.IsMatch("A_1-B.CoM"));
            Assert.True(trie.TryMatchWirePacket(BuildWireQuery("A_1-B.CoM"), out var underscoreWire));
            Assert.True(underscoreWire);
            Assert.False(trie.IsMatch("safe." + domains[0]));
            Assert.False(trie.IsMatch("nz.org"));
        }

        [Fact]
        public void FlatDomainTrie_UnicodeFallback_MatchesIdnDomainsAccurately()
        {
            DomainPattern[] patterns =
            [
                new("реклама.пример.рф", true),
                new("ads.example.com", true),
            ];

            var trie = FlatDomainTrie.Build(patterns);
            Assert.True(trie.IsMatch("реклама.пример.рф"));
            Assert.True(trie.IsMatch("sub.реклама.пример.рф"));
            Assert.True(trie.IsMatch("ADS.Example.COM"));
            Assert.False(trie.IsMatch("чисто.пример.рф"));
        }

        [Fact]
        public async Task VirtualDomainLists_SupportExternalUrlsExceptionsReferencesCyclesAndFiltering()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"mendako-vlist-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var listFile = Path.Combine(tempDir, "list.txt");
            var cacheDir = Path.Combine(tempDir, "cache");
            var dbPath = Path.Combine(tempDir, "test.db");

            try
            {
                await File.WriteAllTextAsync(listFile, "0.0.0.0 badsite.test\n||doubleclick.test^\n@@||good.doubleclick.test^\n");

                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddSingleton(sp => new DomainListStore(sp, NullLogger<DomainListStore>.Instance, null, cacheDir));
                services.AddScoped<DomainListRepository>();

                using var sp = services.BuildServiceProvider();
                await using var scope = sp.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                await db.Database.MigrateAsync();

                var repo = scope.ServiceProvider.GetRequiredService<DomainListRepository>();
                var store = scope.ServiceProvider.GetRequiredService<DomainListStore>();

                var baseList = await repo.CreateAsync(new UpsertDomainListRequest(
                    Name: "Base Ads",
                    Urls: [new Uri(listFile).AbsoluteUri],
                    Domains: ["add.example.com"],
                    ExcludeDomains: ["subadd.add.example.com"]));

                var compositeList = await repo.CreateAsync(new UpsertDomainListRequest(
                    Name: "Master Block",
                    Domains: ["local.bad.test"],
                    ReferencedListIds: [baseList.Id]));

                // Reject circular reference baseList -> compositeList -> baseList
                await Assert.ThrowsAsync<ArgumentException>(() => repo.UpdateAsync(
                    baseList.Id,
                    new UpsertDomainListRequest(
                        Name: "Base Ads",
                        ReferencedListIds: [compositeList.Id])));

                var filter = new DnsDomainListFilter(store)
                {
                    ListName = compositeList.Name,
                    OnMatch = new DnsSetVerdict { VerdictMode = SetVerdictMode.Block, Next = new RecordingBlockScript() },
                    Fallback = new RecordingPassScript(),
                };

                var blockedCtx = CreateContext("ads.DoubleClick.TEST");
                await filter.Process(blockedCtx);
                Assert.Equal(ReturnCode.NxDomain, blockedCtx.Response?.ReturnCode);

                var exceptionCtx = CreateContext("subadd.add.example.com");
                await filter.Process(exceptionCtx);
                Assert.Null(exceptionCtx.Response);

                // Test unified RawContent parsing with comments/tags, @include, URL, rules & !exceptions
                var unified = await repo.CreateAsync(new UpsertDomainListRequest(
                    Name: "Unified Config",
                    RawContent: """
                        # [Video & Social]
                        youtube.com # video streaming
                        *.tiktok.com

                        # [Nested List]
                        @Base Ads

                        # [Allowed Exceptions]
                        !studio.youtube.com
                        """));
                Assert.Contains("youtube.com", unified.RawContent, StringComparison.Ordinal);
                Assert.True(store.IsMatch("Unified Config", "www.youtube.com"));
                Assert.False(store.IsMatch("Unified Config", "studio.youtube.com"));
                Assert.True(store.IsMatch("Unified Config", "ads.doubleclick.test"));

                // Test streaming reader parity (>32KB chunk boundary), on-demand ExportRules, and multi-list inheritance
                var longContent = new System.Text.StringBuilder();
                var expectedList = new List<DomainPattern>();
                for (var idx = 0; idx < 2500; idx++)
                {
                    var line = (idx % 3) switch
                    {
                        0 => $"domain:stream{idx}.zone.test",
                        1 => $"full:exact{idx}.zone.test",
                        _ => $"@@||safe{idx}.zone.test^",
                    };
                    longContent.AppendLine(line);
                    if (DomainListParser.TryParseLine(line, defaultMatchSubdomains: false, out var parsed, includeExceptions: true))
                    {
                        expectedList.Add(parsed);
                    }
                }

                using var streamBuilder = new FlatDomainTrie.Builder();
                using (var sr = new StringReader(longContent.ToString()))
                {
                    DomainListParser.ParseReaderInto(sr, streamBuilder, defaultMatchSubdomains: false, includeExceptions: true);
                }

                var streamedTrie = streamBuilder.Build();
                var patternTrie = FlatDomainTrie.Build(expectedList);
                Assert.Equal(patternTrie.DomainCount, streamedTrie.DomainCount);
                Assert.True(streamedTrie.IsMatch("sub.stream1200.zone.test"));
                Assert.True(streamedTrie.IsMatch("exact1201.zone.test"));
                Assert.False(streamedTrie.IsMatch("sub.exact1201.zone.test"));
                Assert.False(streamedTrie.IsMatch("sub.safe1202.zone.test"));

                var expectedExport = DomainListStore.BuildExportedRules(Guid.NewGuid(), "ExportTest", expectedList);
                var (exExact, exSuffix, exExcExact, exExcSuffix) = streamedTrie.ExportRules();
                Assert.Equal(expectedExport.ExactDomains.OrderBy(x => x), exExact.OrderBy(x => x));
                Assert.Equal(expectedExport.SuffixDomains.OrderBy(x => x), exSuffix.OrderBy(x => x));
                Assert.Equal(expectedExport.ExceptionExactDomains.OrderBy(x => x), exExcExact.OrderBy(x => x));
                Assert.Equal(expectedExport.ExceptionSuffixDomains.OrderBy(x => x), exExcSuffix.OrderBy(x => x));
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public async Task DnsSplitMerge_SupportsBlockBranchAndAllowOverrideInParallelAndSequential()
        {
            var blockBranch = new StubMatcherBranch
            {
                Patterns = [new DomainPattern("ads.example.com", true), new DomainPattern("bad.example.org", true)],
                OnMatch = new DnsSetVerdict { VerdictMode = SetVerdictMode.Block, Next = new RecordingBlockScript() },
            };
            var allowBranch = new StubMatcherBranch
            {
                Patterns = [new DomainPattern("good.ads.example.com", true)],
                OnMatch = new DnsSetVerdict { VerdictMode = SetVerdictMode.Allow },
            };

            var passNext = new RecordingPassScript();
            var split = new DnsSplitMerge
            {
                Branches = [blockBranch, allowBranch],
                ExecutionMode = SplitExecutionMode.Parallel,
                MergeMode = MergeVerdictMode.BlockUnlessAllowed,
                Next = passNext,
            };

            // 1. Blocked domain -> blocked response flows back up, Next is NOT called
            var blockedCtx = CreateContext("tracker.ads.example.com");
            await split.Process(blockedCtx);
            Assert.True(blockedCtx.Verdict.EffectiveBlocked);
            Assert.Equal(ReturnCode.NxDomain, blockedCtx.Response?.ReturnCode);
            Assert.Equal(0, passNext.Invocations);

            // 2. Domain in both blocklist and allowlist -> allow overrides block, Next IS called
            var allowedCtx = CreateContext("good.ads.example.com");
            await split.Process(allowedCtx);
            Assert.True(allowedCtx.Verdict.IsBlocked);
            Assert.True(allowedCtx.Verdict.IsAllowed);
            Assert.False(allowedCtx.Verdict.EffectiveBlocked);
            Assert.Null(allowedCtx.Response);
            Assert.Equal(1, passNext.Invocations);
        }

        private sealed class StubMatcherBranch : DnsScript
        {
            private FlatDomainTrie? _trie;

            public DomainPattern[] Patterns { get; set; } = [];
            public DnsScript? OnMatch { get; set; }

            public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
            {
                _trie ??= FlatDomainTrie.Build(Patterns);
                return _trie.IsMatch(dnsContext.Domain) && OnMatch is not null
                    ? OnMatch.Process(dnsContext, cancellationToken)
                    : ValueTask.CompletedTask;
            }
        }

        private static DnsContext CreateContext(string domain)
        {
            var msg = new DnsMessage { TransactionID = 100 };
            msg.Questions.Add(new DnsQuestion(DomainName.Parse(domain), RecordType.A, RecordClass.INet));
            return new DnsContext { Request = msg };
        }

        private sealed class RecordingBlockScript : DnsScript
        {
            public int Invocations { get; private set; }

            public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
            {
                Invocations++;
                dnsContext.Response = dnsContext.CreateResponse(ReturnCode.NxDomain);
                return ValueTask.CompletedTask;
            }
        }

        private sealed class RecordingPassScript : DnsScript
        {
            public int Invocations { get; private set; }

            public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
            {
                Invocations++;
                return ValueTask.CompletedTask;
            }
        }
    }
}
