using Mendako.DTOs;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/status")]
    public class StatusController(GraphManager<DnsScript> graphManager, ScriptManager<DnsScript> scriptManager) : ControllerBase
    {
        [HttpGet]
        public ActionResult<ServiceStatusDto> Get()
        {
            var nodes = graphManager.CurrentGraph.GetAllNodes();
            var scripts = scriptManager.GetScripts().ToList();

            return Ok(new ServiceStatusDto(
                Service: "Mendako DNS",
                Status: "running",
                Transports: ["UDP :53", "TCP :53", "DoH /dns-query"],
                PipelineNodeCount: nodes.Count,
                DiscoveredScriptCount: scripts.Count,
                UtcTime: DateTime.UtcNow));
        }
    }
}
