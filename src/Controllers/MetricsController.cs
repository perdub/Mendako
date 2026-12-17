#if ENABLE_METRICS
using Mendako.DTOs;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/metrics")]
    public class MetricsController(SystemMetricsService metricsService) : ControllerBase
    {
        [HttpGet]
        public ActionResult<MetricsOverviewDto> Get()
        {
            return Ok(metricsService.GetOverview());
        }

        [HttpGet("runtime")]
        public ActionResult<RuntimeGcMetricsDto> GetRuntime()
        {
            return Ok(metricsService.GetRuntimeGcMetrics());
        }
    }
}
#endif
