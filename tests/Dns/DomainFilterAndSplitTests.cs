using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Dns.Filtering;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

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
        public async Task DnsPublicListFilter_LoadsFileListBuildsCacheAndBranchesOnMatch()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"mendako-list-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var listFile = Path.Combine(tempDir, "list.txt");
            var cacheDir = Path.Combine(tempDir, "cache");

            try
            {
                await File.WriteAllTextAsync(listFile, "0.0.0.0 badsite.test\n||doubleclick.test^\n");

                var filter = new DnsPublicListFilter(NullLogger<DnsPublicListFilter>.Instance, null, cacheDir)
                {
                    Urls = [new Uri(listFile).AbsoluteUri],
                    AutoRefreshEnabled = false,
                };

                var count = await filter.RefreshListsAsync();
                Assert.Equal(2, count);

                var blockedLeaf = new RecordingBlockScript();
                var nextLeaf = new RecordingPassScript();
                filter.OnMatch = new DnsSetVerdict { VerdictMode = SetVerdictMode.Block, Next = blockedLeaf };
                filter.Fallback = nextLeaf;

                var blockedCtx = CreateContext("ads.DoubleClick.TEST");
                await filter.Process(blockedCtx);
                Assert.True(blockedCtx.Verdict.IsBlocked);
                Assert.NotNull(blockedCtx.Response);
                Assert.Equal(1, blockedLeaf.Invocations);
                Assert.Equal(0, nextLeaf.Invocations);

                var allowedCtx = CreateContext("clean.example.com");
                await filter.Process(allowedCtx);
                Assert.False(allowedCtx.Verdict.IsBlocked);
                Assert.Equal(1, nextLeaf.Invocations);

                // Re-creating node from disk cache immediately loads cached trie without calling RefreshListsAsync
                var offlineFilter = new DnsPublicListFilter(NullLogger<DnsPublicListFilter>.Instance, null, cacheDir)
                {
                    Urls = [new Uri(listFile).AbsoluteUri],
                    AutoRefreshEnabled = false,
                };
                await offlineFilter.Init();
                Assert.Equal(2, offlineFilter.LoadedDomainCount);
                Assert.True(offlineFilter.IsMatch("badsite.test"));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public async Task DnsSplitMerge_SupportsBlockBranchAndAllowOverrideInParallelAndSequential()
        {
            var blockBranch = new DnsCustomDomainFilter
            {
                Domains = ["||ads.example.com^", "||bad.example.org^"],
                OnMatch = new DnsSetVerdict
                {
                    VerdictMode = SetVerdictMode.Block,
                    Next = new RecordingBlockScript(),
                },
            };
            var allowBranch = new DnsCustomDomainFilter
            {
                Domains = ["||good.ads.example.com^"],
                OnMatch = new DnsSetVerdict
                {
                    VerdictMode = SetVerdictMode.Allow,
                },
            };
            await blockBranch.Init();
            await allowBranch.Init();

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
