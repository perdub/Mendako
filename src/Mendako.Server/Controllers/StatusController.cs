using Mendako.DTOs;
using Mendako.Services;
using Mendako.Utils;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/status")]
    public class StatusController(
        NetworkInterfaceMonitorService networkMonitor,
        AppRuntimeInfo runtimeInfo) : ControllerBase
    {
        [HttpGet]
        public ActionResult<ServiceStatusDto> Get()
        {
            var now = DateTime.UtcNow;
            var (version, commit) = runtimeInfo.GetVersionInfo();

            var rawInterfaces = networkMonitor.CurrentInterfaces;
            if (rawInterfaces.Count == 0)
            {
                rawInterfaces = networkMonitor.ScanAndLogInterfaces();
            }

            var interfaces = rawInterfaces
                .Select(NetworkAddressClassifier.ClassifyInterface)
                .OrderBy(i => i.Category switch
                {
                    "primary" => 0,
                    "virtual" => 1,
                    _ => 2,
                })
                .ThenByDescending(i => string.Equals(i.Status, "Up", StringComparison.OrdinalIgnoreCase))
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Ok(new ServiceStatusDto(
                Version: version,
                Commit: commit,
                StartedAtUtc: runtimeInfo.StartedAtUtc,
                UptimeSeconds: Math.Max(0, (now - runtimeInfo.StartedAtUtc).TotalSeconds),
                Interfaces: interfaces,
                UtcTime: now));
        }
    }
}
