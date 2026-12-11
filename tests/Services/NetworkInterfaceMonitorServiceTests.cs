using Mendako.Services;
using Microsoft.Extensions.Logging.Abstractions;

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
    }
}
