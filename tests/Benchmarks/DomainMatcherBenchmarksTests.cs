using System.Collections.Frozen;
using System.Diagnostics;
using Mendako.Dns.Filtering;
using Xunit.Abstractions;

namespace tests.Benchmarks
{
    public class DomainMatcherBenchmarksTests(ITestOutputHelper output)
    {
        [Theory]
        [Trait("Category", "Benchmark")]
        [InlineData(10_000, 50_000)]
        [InlineData(100_000, 50_000)]
        public void CompareDomainMatcherStructures(int ruleCount, int lookupCount)
        {
            var patterns = new DomainPattern[ruleCount];
            for (var i = 0; i < ruleCount; i++)
            {
                patterns[i] = new DomainPattern($"tracker{i}.sub{i % 25}.adnet{i % 200}.com", MatchSubdomains: true);
            }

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
            var flatTrieResult = Measure("FlatDomainTrie(Span)", () => FlatDomainTrie.Build(patterns), queries, static (t, q) => t.IsMatch(q));

            Assert.Equal(naiveResult.Hits, spanHashResult.Hits);
            Assert.Equal(naiveResult.Hits, frozenResult.Hits);
            Assert.Equal(naiveResult.Hits, objectTrieResult.Hits);
            Assert.Equal(naiveResult.Hits, flatTrieResult.Hits);

            Assert.Equal(0, flatTrieResult.LookupAllocatedBytes);
            Assert.Equal(0, spanHashResult.LookupAllocatedBytes);

            output.WriteLine($"Rules={ruleCount:N0}, Lookups={lookupCount:N0}, ExpectedHits={naiveResult.Hits:N0}");
            foreach (var r in new[] { naiveResult, spanHashResult, frozenResult, objectTrieResult, flatTrieResult })
            {
                output.WriteLine(
                    $"{r.Name,-22} | Build={r.BuildMs,7:F1}ms | Mem={r.RetainedBytes / 1024.0,9:F1}KB | Lookup={r.LookupMs,7:F2}ms ({r.NsPerLookup,6:F1} ns/op) | Alloc={r.LookupAllocatedBytes:N0} B");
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

            var memBefore = GC.GetTotalMemory(forceFullCollection: true);
            var swBuild = Stopwatch.StartNew();
            var state = build();
            swBuild.Stop();
            var memAfter = GC.GetTotalMemory(forceFullCollection: false);

            // Warmup
            for (var i = 0; i < Math.Min(1000, queries.Length); i++)
            {
                _ = lookup(state, queries[i]);
            }

            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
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
            var allocAfter = GC.GetAllocatedBytesForCurrentThread();

            GC.KeepAlive(state);

            return new BenchmarkResult(
                name,
                swBuild.Elapsed.TotalMilliseconds,
                Math.Max(0, memAfter - memBefore),
                lookupElapsed.TotalMilliseconds,
                lookupElapsed.TotalNanoseconds / queries.Length,
                Math.Max(0, allocAfter - allocBefore),
                hits);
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
            long RetainedBytes,
            double LookupMs,
            double NsPerLookup,
            long LookupAllocatedBytes,
            int Hits);
    }
}
