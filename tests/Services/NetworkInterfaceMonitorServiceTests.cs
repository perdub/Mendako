using Mendako.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AppContext = Mendako.AppContext;

namespace tests.Services
{
    public class NetworkInterfaceMonitorServiceTests
    {
        [Fact]
        public void ScanAndLogInterfaces_PopulatesCurrentInterfaces()
        {
            using var service = new NetworkInterfaceMonitorService(NullLogger<NetworkInterfaceMonitorService>.Instance);

            var snapshot = service.ScanAndLogInterfaces();

            Assert.NotEmpty(snapshot);
            Assert.Same(snapshot, service.CurrentInterfaces);
        }

        [Fact]
        public async Task PersistSnapshotAsync_WritesInterfacesToDatabase()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"mendako-nics-{Guid.NewGuid():N}.db");
            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={dbPath}"));

                using var sp = services.BuildServiceProvider();
                await using (var scope = sp.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.MigrateAsync();
                }

                using var service = new NetworkInterfaceMonitorService(
                    NullLogger<NetworkInterfaceMonitorService>.Instance,
                    sp);

                var snapshot = service.ScanAndLogInterfaces();
                await service.PersistSnapshotAsync(snapshot);

                await using (var verifyScope = sp.CreateAsyncScope())
                {
                    var db = verifyScope.ServiceProvider.GetRequiredService<AppContext>();
                    var rows = await db.NetworkInterfaces.ToListAsync();
                    Assert.Equal(snapshot.Count, rows.Count);
                    Assert.All(rows, r => Assert.Equal(Environment.MachineName, r.NodeName));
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
    }
}
