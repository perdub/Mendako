using System.Collections.Frozen;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Mendako.Dns.Filtering;
using Mendako.DTOs;
using Mendako.Repositories;
using Mendako.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;
using AppContext = Mendako.AppContext;

namespace tests.Benchmarks
{
    public class DomainMatcherBenchmarksTests(ITestOutputHelper output)
    {
        [Theory]
        [Trait("Category", "Benchmark")]
        [InlineData(10_000, 50_000)]
        [InlineData(100_000, 100_000)]
        [InlineData(300_000, 100_000)]
        public void CompareDomainMatcherStructures(int ruleCount, int lookupCount)
        {
            var patterns = new DomainPattern[ruleCount];
            var rawTextBuilder = new StringBuilder(ruleCount * 36);
            for (var i = 0; i < ruleCount; i++)
            {
                var domain = $"tracker{i}.sub{i % 25}.adnet{i % 200}.com";
                patterns[i] = new DomainPattern(domain, MatchSubdomains: true);
                rawTextBuilder.Append("||").Append(domain).Append("^\n");
            }
            var rawText = rawTextBuilder.ToString();

            var queries = new string[lookupCount];
            for (var i = 0; i < lookupCount; i++)
            {
                queries[i] = (i & 1) == 0
                    ? $"Deep.Pixel.Tracker{i % ruleCount}.Sub{(i % ruleCount) % 25}.AdNet{(i % ruleCount) % 200}.CoM"
                    : $"api{i}.clean-service{i % 300}.org";
            }

            var naiveResult = Measure("NaiveHashSet(string)", () => BuildNaiveHashSet(patterns), queries, static (s, q) => MatchNaiveHashSet(s, q));
            var spanHashResult = Measure("HashSet<Span>", () => HashSetDomainMatcher.Build(patterns), queries, static (m, q) => m.IsMatch(q));
            var frozenResult = Measure("FrozenSet<Span>", () => BuildFrozenMatcher(patterns), queries, static (m, q) => MatchFrozen(m, q));
            var objectTrieResult = Measure("ObjectTrie(Dict)", () => BuildObjectTrie(patterns), queries, static (t, q) => t.IsMatch(q));
            var flatTrieResult = Measure("FlatTrie(patterns)", () => FlatDomainTrie.Build(patterns), queries, static (t, q) => t.IsMatch(q));
            var streamTrieResult = Measure(
                "FlatTrie(Stream)",
                () =>
                {
                    using var b = new FlatDomainTrie.Builder();
                    using var sr = new StringReader(rawText);
                    DomainListParser.ParseReaderInto(sr, b, defaultMatchSubdomains: true, includeExceptions: true);
                    return b.Build();
                },
                queries,
                static (t, q) => t.IsMatch(q));

            Assert.Equal(naiveResult.Hits, spanHashResult.Hits);
            Assert.Equal(naiveResult.Hits, frozenResult.Hits);
            Assert.Equal(naiveResult.Hits, objectTrieResult.Hits);
            Assert.Equal(naiveResult.Hits, flatTrieResult.Hits);
            Assert.Equal(naiveResult.Hits, streamTrieResult.Hits);

            Assert.Equal(0, flatTrieResult.LookupAllocatedBytes);
            Assert.Equal(0, streamTrieResult.LookupAllocatedBytes);
            Assert.Equal(0, spanHashResult.LookupAllocatedBytes);

            output.WriteLine($"Rules={ruleCount:N0}, Lookups={lookupCount:N0}, ExpectedHits={naiveResult.Hits:N0}");
            foreach (var r in new[] { naiveResult, spanHashResult, frozenResult, objectTrieResult, flatTrieResult, streamTrieResult })
            {
                output.WriteLine(
                    $"{r.Name,-20} | Build={r.BuildMs,7:F1}ms | Alloc={r.BuildAllocMB,6:F2}MB | GC(0/1/2)={r.Gen0}/{r.Gen1}/{r.Gen2} | Retained={r.RetainedMB,6:F2}MB | Lookup={r.LookupMs,6:F2}ms ({r.NsPerLookup,6:F1} ns/op) | LookupAlloc={r.LookupAllocatedBytes:N0}B");
            }
        }

        [Theory]
        [Trait("Category", "Benchmark")]
        [InlineData(100_000)]
        [InlineData(300_000)]
        public void BenchmarkTrieBuilderInsertWireLookupAndExport(int ruleCount)
        {
            var domains = new string[ruleCount];
            for (var i = 0; i < ruleCount; i++)
            {
                domains[i] = $"tracker{i}.sub{i % 25}.adnet{i % 200}.com";
            }

            const int queryCount = 100_000;
            var hitQueries = new string[queryCount];
            var missQueries = new string[queryCount];
            var hitPackets = new byte[queryCount][];
            var missPackets = new byte[queryCount][];
            for (var i = 0; i < queryCount; i++)
            {
                hitQueries[i] = $"Deep.Pixel.Tracker{i % ruleCount}.Sub{(i % ruleCount) % 25}.AdNet{(i % ruleCount) % 200}.CoM";
                missQueries[i] = $"api{i}.clean-service{i % 300}.org";
                hitPackets[i] = BuildWireQueryPacket(hitQueries[i]);
                missPackets[i] = BuildWireQueryPacket(missQueries[i]);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var g0Before = GC.CollectionCount(0);
            var g1Before = GC.CollectionCount(1);
            var g2Before = GC.CollectionCount(2);
            var memBefore = GC.GetTotalMemory(forceFullCollection: true);
            var allocBefore = GC.GetTotalAllocatedBytes(precise: true);

            var swInsert = Stopwatch.StartNew();
            using var builder = new FlatDomainTrie.Builder();
            for (var i = 0; i < domains.Length; i++)
            {
                builder.Add(domains[i], matchSubdomains: (i & 7) != 0, isException: (i % 50) == 0);
            }
            swInsert.Stop();

            var swBuild = Stopwatch.StartNew();
            var trie = builder.Build();
            swBuild.Stop();

            var allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            var memAfter = GC.GetTotalMemory(forceFullCollection: true);
            var g0 = GC.CollectionCount(0) - g0Before;
            var g1 = GC.CollectionCount(1) - g1Before;
            var g2 = GC.CollectionCount(2) - g2Before;

            // Warmup lookups
            for (var i = 0; i < 1000; i++)
            {
                _ = trie.IsMatch(hitQueries[i]);
                _ = trie.IsMatch(missQueries[i]);
                _ = trie.TryMatchWirePacket(hitPackets[i], out _);
                _ = trie.TryMatchWirePacket(missPackets[i], out _);
            }

            var strHits = 0;
            var strAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            var tsStrHit = Stopwatch.GetTimestamp();
            for (var i = 0; i < queryCount; i++)
            {
                if (trie.IsMatch(hitQueries[i])) strHits++;
            }
            var elStrHit = Stopwatch.GetElapsedTime(tsStrHit);
            var strAlloc = GC.GetAllocatedBytesForCurrentThread() - strAllocBefore;

            var strMisses = 0;
            var tsStrMiss = Stopwatch.GetTimestamp();
            for (var i = 0; i < queryCount; i++)
            {
                if (!trie.IsMatch(missQueries[i])) strMisses++;
            }
            var elStrMiss = Stopwatch.GetElapsedTime(tsStrMiss);

            var wireHits = 0;
            var wireAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            var tsWireHit = Stopwatch.GetTimestamp();
            for (var i = 0; i < queryCount; i++)
            {
                if (trie.TryMatchWirePacket(hitPackets[i], out var matched) && matched) wireHits++;
            }
            var elWireHit = Stopwatch.GetElapsedTime(tsWireHit);
            var wireAlloc = GC.GetAllocatedBytesForCurrentThread() - wireAllocBefore;

            var wireMisses = 0;
            var tsWireMiss = Stopwatch.GetTimestamp();
            for (var i = 0; i < queryCount; i++)
            {
                if (trie.TryMatchWirePacket(missPackets[i], out var matched) && !matched) wireMisses++;
            }
            var elWireMiss = Stopwatch.GetElapsedTime(tsWireMiss);

            var exportAllocBefore = GC.GetTotalAllocatedBytes(precise: true);
            var tsExport = Stopwatch.GetTimestamp();
            var (exact, suffixes, excExact, excSuffixes) = trie.ExportRules();
            var elExport = Stopwatch.GetElapsedTime(tsExport);
            var exportAllocMB = (GC.GetTotalAllocatedBytes(precise: true) - exportAllocBefore) / (1024.0 * 1024.0);

            Assert.Equal(0, strAlloc);
            Assert.Equal(0, wireAlloc);
            Assert.Equal(queryCount, wireMisses);
            Assert.Equal(queryCount, strMisses);
            Assert.Equal(strHits, wireHits);

            var insertThroughput = ruleCount / swInsert.Elapsed.TotalSeconds;
            output.WriteLine($"Trie Lifecycle Benchmark (Rules={ruleCount:N0}, Nodes={trie.NodeCount:N0}, Edges={trie.EdgeCount:N0}):");
            output.WriteLine($"  Insert (Builder.Add) : {swInsert.Elapsed.TotalMilliseconds,7:F1}ms ({insertThroughput / 1000.0,7:F1}k domains/sec)");
            output.WriteLine($"  Compile (BFS+Radix)  : {swBuild.Elapsed.TotalMilliseconds,7:F1}ms | TotalAlloc={(allocAfter - allocBefore) / (1024.0 * 1024.0),6:F2}MB | Retained={(memAfter - memBefore) / (1024.0 * 1024.0),6:F2}MB | GC={g0}/{g1}/{g2}");
            output.WriteLine($"  String Hit Lookup    : {elStrHit.TotalMilliseconds,7:F2}ms ({elStrHit.TotalNanoseconds / queryCount,6:F1} ns/op) | Hits={strHits:N0} | Alloc={strAlloc}B");
            output.WriteLine($"  String Miss Lookup   : {elStrMiss.TotalMilliseconds,7:F2}ms ({elStrMiss.TotalNanoseconds / queryCount,6:F1} ns/op)");
            output.WriteLine($"  Wire Hit Lookup      : {elWireHit.TotalMilliseconds,7:F2}ms ({elWireHit.TotalNanoseconds / queryCount,6:F1} ns/op) | Hits={wireHits:N0} | Alloc={wireAlloc}B");
            output.WriteLine($"  Wire Miss Lookup     : {elWireMiss.TotalMilliseconds,7:F2}ms ({elWireMiss.TotalNanoseconds / queryCount,6:F1} ns/op)");
            output.WriteLine($"  On-demand ExportRules: {elExport.TotalMilliseconds,7:F1}ms | Alloc={exportAllocMB,6:F2}MB | Exported={exact.Length + suffixes.Length + excExact.Length + excSuffixes.Length:N0}");
        }

        [Fact]
        [Trait("Category", "Benchmark")]
        public async Task BenchmarkDomainListStoreParallelReload()
        {
            const int listCount = 8;
            const int rulesPerList = 10_000;
            const int simulatedLatencyMs = 150;

            var tempDir = Path.Combine(Path.GetTempPath(), $"mendako-bench-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var dbPath = Path.Combine(tempDir, "bench.db");
            var cacheDir = Path.Combine(tempDir, "cache");

            var payloads = new byte[listCount][];
            for (var i = 0; i < listCount; i++)
            {
                var sb = new StringBuilder(rulesPerList * 32);
                for (var j = 0; j < rulesPerList; j++)
                {
                    sb.Append("||ad").Append(j).Append(".feed").Append(i).Append(".bench.test^\n");
                }
                payloads[i] = Encoding.UTF8.GetBytes(sb.ToString());
            }

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var inFlight = 0;
            var maxConcurrent = 0;
            using var serverCts = new CancellationTokenSource();

            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    try
                    {
                        var client = await listener.AcceptTcpClientAsync(serverCts.Token);
                        _ = Task.Run(async () =>
                        {
                            using (client)
                            {
                                var cur = Interlocked.Increment(ref inFlight);
                                int prev;
                                do { prev = maxConcurrent; }
                                while (cur > prev && Interlocked.CompareExchange(ref maxConcurrent, cur, prev) != prev);

                                await using var stream = client.GetStream();
                                var buf = new byte[1024];
                                var n = await stream.ReadAsync(buf);
                                var reqLine = Encoding.ASCII.GetString(buf, 0, n);
                                var path = reqLine.Split(' ')[1].TrimStart('/');
                                var idx = int.TryParse(path, out var parsedIdx) && parsedIdx >= 0 && parsedIdx < listCount ? parsedIdx : 0;

                                await Task.Delay(simulatedLatencyMs);
                                var body = payloads[idx];
                                var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                                await stream.WriteAsync(header);
                                await stream.WriteAsync(body);

                                Interlocked.Decrement(ref inFlight);
                            }
                        });
                    }
                    catch
                    {
                        break;
                    }
                }
            });

            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddHttpClient();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));
                services.AddSingleton(sp => new DomainListStore(sp, NullLogger<DomainListStore>.Instance, sp.GetRequiredService<IHttpClientFactory>(), cacheDir));
                services.AddScoped<DomainListRepository>();

                using var sp = services.BuildServiceProvider();
                await using var scope = sp.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                await db.Database.MigrateAsync();

                var repo = scope.ServiceProvider.GetRequiredService<DomainListRepository>();
                var store = scope.ServiceProvider.GetRequiredService<DomainListStore>();

                for (var i = 0; i < listCount; i++)
                {
                    await repo.CreateAsync(new UpsertDomainListRequest(
                        Name: $"BenchList{i}",
                        Urls: [$"http://127.0.0.1:{port}/{i}"],
                        MatchSubdomains: true));
                }

                maxConcurrent = 0;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                var swCold = Stopwatch.StartNew();
                await store.ReloadFromDbAsync(fetchExternalUrls: true);
                swCold.Stop();
                var coldAllocMB = (GC.GetTotalAllocatedBytes(precise: true) - allocBefore) / (1024.0 * 1024.0);

                var allocWarmBefore = GC.GetTotalAllocatedBytes(precise: true);
                var swWarm = Stopwatch.StartNew();
                await store.ReloadFromDbAsync(fetchExternalUrls: false);
                swWarm.Stop();
                var warmAllocMB = (GC.GetTotalAllocatedBytes(precise: true) - allocWarmBefore) / (1024.0 * 1024.0);

                // Create and edit a small 5-domain list while all 80k external rules remain unchanged
                var smallList = await repo.CreateAsync(new UpsertDomainListRequest(
                    Name: "SmallFiveRule",
                    Domains: ["a.example.org", "b.example.org", "c.example.org", "d.example.org", "e.example.org"],
                    MatchSubdomains: true));

                var allocIncBefore = GC.GetTotalAllocatedBytes(precise: true);
                var swInc = Stopwatch.StartNew();
                await repo.UpdateAsync(smallList.Id, new UpsertDomainListRequest(
                    Name: "SmallFiveRule",
                    Domains: ["a.example.org", "b.example.org", "c.example.org", "d.example.org", "f.example.org"],
                    MatchSubdomains: true));
                swInc.Stop();
                var incAllocKB = (GC.GetTotalAllocatedBytes(precise: true) - allocIncBefore) / 1024.0;

                Assert.True(maxConcurrent >= 6, $"Expected parallel HTTP fetch across lists, got maxConcurrent={maxConcurrent}");
                Assert.True(store.IsMatch("BenchList7", "sub.ad9999.feed7.bench.test"));
                Assert.True(store.IsMatch("SmallFiveRule", "sub.f.example.org"));
                Assert.False(store.IsMatch("SmallFiveRule", "e.example.org"));

                output.WriteLine($"DomainListStore Multi-List Reload ({listCount} lists x {rulesPerList:N0} rules = {listCount * rulesPerList:N0} total, {simulatedLatencyMs}ms/URL HTTP delay):");
                output.WriteLine($"  Cold Parallel Fetch+Build : {swCold.Elapsed.TotalMilliseconds,6:F1}ms | MaxConcurrent={maxConcurrent}/{listCount} | Alloc={coldAllocMB,5:F2}MB");
                output.WriteLine($"  Warm Disk Cache Rebuild   : {swWarm.Elapsed.TotalMilliseconds,6:F1}ms | Alloc={warmAllocMB,5:F2}MB");
                output.WriteLine($"  Incremental 5-domain Edit : {swInc.Elapsed.TotalMilliseconds,6:F1}ms | Alloc={incAllocKB,6:F1}KB");
            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                SqliteConnection.ClearAllPools();
                try { await serverTask; } catch { }
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        private static BenchmarkResult Measure<TState>(
            string name,
            Func<TState> build,
            string[] queries,
            Func<TState, string, bool> lookup)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var g0Before = GC.CollectionCount(0);
            var g1Before = GC.CollectionCount(1);
            var g2Before = GC.CollectionCount(2);
            var memBefore = GC.GetTotalMemory(forceFullCollection: true);
            var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            var swBuild = Stopwatch.StartNew();
            var state = build();
            swBuild.Stop();
            var allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            var memAfter = GC.GetTotalMemory(forceFullCollection: true);
            var g0 = GC.CollectionCount(0) - g0Before;
            var g1 = GC.CollectionCount(1) - g1Before;
            var g2 = GC.CollectionCount(2) - g2Before;

            // Warmup
            for (var i = 0; i < Math.Min(1000, queries.Length); i++)
            {
                _ = lookup(state, queries[i]);
            }

            var lookupAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            var startTs = Stopwatch.GetTimestamp();
            var hits = 0;
            for (var i = 0; i < queries.Length; i++)
            {
                if (lookup(state, queries[i]))
                {
                    hits++;
                }
            }
            var lookupElapsed = Stopwatch.GetElapsedTime(startTs);
            var lookupAllocAfter = GC.GetAllocatedBytesForCurrentThread();

            GC.KeepAlive(state);

            return new BenchmarkResult(
                name,
                swBuild.Elapsed.TotalMilliseconds,
                Math.Max(0, allocAfter - allocBefore) / (1024.0 * 1024.0),
                Math.Max(0, memAfter - memBefore) / (1024.0 * 1024.0),
                g0,
                g1,
                g2,
                lookupElapsed.TotalMilliseconds,
                lookupElapsed.TotalNanoseconds / queries.Length,
                Math.Max(0, lookupAllocAfter - lookupAllocBefore),
                hits);
        }

        private static byte[] BuildWireQueryPacket(string domain)
        {
            var labels = domain.TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
            var buf = new List<byte>(domain.Length + 20)
            {
                0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            };
            foreach (var lbl in labels)
            {
                var bytes = Encoding.ASCII.GetBytes(lbl);
                buf.Add((byte)bytes.Length);
                buf.AddRange(bytes);
            }
            buf.Add(0x00);
            buf.AddRange(new byte[] { 0x00, 0x01, 0x00, 0x01 });
            return buf.ToArray();
        }

        private static HashSet<string> BuildNaiveHashSet(DomainPattern[] patterns)
        {
            var set = new HashSet<string>(patterns.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var p in patterns)
            {
                set.Add(p.Domain);
            }
            return set;
        }

        private static bool MatchNaiveHashSet(HashSet<string> set, string domain)
        {
            var parts = domain.TrimEnd('.').Split('.');
            for (var i = 0; i < parts.Length; i++)
            {
                var candidate = string.Join('.', parts, i, parts.Length - i);
                if (set.Contains(candidate))
                {
                    return true;
                }
            }
            return false;
        }

        private static FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> BuildFrozenMatcher(DomainPattern[] patterns)
        {
            var set = patterns.Select(p => p.Domain).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
            return set.GetAlternateLookup<ReadOnlySpan<char>>();
        }

        private static bool MatchFrozen(FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup, string domain)
        {
            var span = domain.AsSpan().Trim('.');
            while (!span.IsEmpty)
            {
                if (lookup.Contains(span))
                {
                    return true;
                }

                var dot = span.IndexOf('.');
                if (dot < 0)
                {
                    break;
                }
                span = span[(dot + 1)..];
            }
            return false;
        }

        private static ObjectTrie BuildObjectTrie(DomainPattern[] patterns)
        {
            var trie = new ObjectTrie();
            foreach (var p in patterns)
            {
                trie.Insert(p.Domain, p.MatchSubdomains);
            }
            return trie;
        }

        private sealed class ObjectTrie
        {
            private sealed class Node
            {
                public readonly Dictionary<char, Node> Children = [];
                public bool Terminal;
                public bool MatchSubdomains;
            }

            private readonly Node _root = new();

            public void Insert(string domain, bool matchSubdomains)
            {
                var cur = _root;
                for (var i = domain.Length - 1; i >= 0; i--)
                {
                    var ch = char.ToLowerInvariant(domain[i]);
                    if (!cur.Children.TryGetValue(ch, out var next))
                    {
                        next = new Node();
                        cur.Children[ch] = next;
                    }
                    cur = next;
                }
                cur.Terminal = true;
                cur.MatchSubdomains |= matchSubdomains;
            }

            public bool IsMatch(ReadOnlySpan<char> domain)
            {
                var cur = _root;
                for (var i = domain.Length - 1; i >= 0; i--)
                {
                    var ch = char.ToLowerInvariant(domain[i]);
                    if (!cur.Children.TryGetValue(ch, out cur))
                    {
                        return false;
                    }

                    if (i == 0)
                    {
                        return cur.Terminal;
                    }

                    if (domain[i - 1] == '.' && cur.MatchSubdomains)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        private sealed record BenchmarkResult(
            string Name,
            double BuildMs,
            double BuildAllocMB,
            double RetainedMB,
            int Gen0,
            int Gen1,
            int Gen2,
            double LookupMs,
            double NsPerLookup,
            long LookupAllocatedBytes,
            int Hits);
    }
}
