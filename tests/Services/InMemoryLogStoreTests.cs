using Mendako.Services;
using Microsoft.Extensions.Logging;

namespace tests.Services
{
    public class InMemoryLogStoreTests
    {
        [Fact]
        public void InMemoryLogStore_CapsAt32768Entries_AndSupportsFiltering()
        {
            var store = new InMemoryLogStore();

            const int totalToWrite = InMemoryLogStore.MaxEntries + 15;
            for (var i = 1; i <= totalToWrite; i++)
            {
                var level = i % 10 == 0 ? LogLevel.Warning : LogLevel.Information;
                store.Add(level, "Mendako.Test", i, $"Message #{i}", null);
            }

            var all = store.Query(limit: InMemoryLogStore.MaxEntries);
            Assert.Equal(InMemoryLogStore.MaxEntries, all.Capacity);
            Assert.Equal(InMemoryLogStore.MaxEntries, all.TotalCount);
            Assert.Equal(totalToWrite, all.LatestId);
            Assert.Equal(InMemoryLogStore.MaxEntries, all.Entries.Count);
            Assert.Equal(16, all.Entries[0].Id);
            Assert.Equal(totalToWrite, all.Entries[^1].Id);

            var warnings = store.Query(limit: 50, minLevel: LogLevel.Warning, search: "#327");
            Assert.All(warnings.Entries, entry =>
            {
                Assert.Equal("Warning", entry.Level);
                Assert.Contains("#327", entry.Message, StringComparison.Ordinal);
            });

            var incremental = store.Query(limit: 100, afterId: totalToWrite - 5);
            Assert.Equal(5, incremental.Entries.Count);
            Assert.Equal(totalToWrite - 4, incremental.Entries[0].Id);
        }
    }
}
