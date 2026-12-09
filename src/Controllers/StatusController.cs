using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class StatusController(GraphManager<DnsScript> graphManager, ScriptManager<DnsScript> scriptManager) : ControllerBase
    {
        [HttpGet]
        public IActionResult Get()
        {
            var nodes = graphManager.CurrentGraph.GetAllNodes();
            var scripts = scriptManager.GetScripts().ToList();

            return Ok(new
            {
                service = "Mendako DNS",
                status = "running",
                transports = new[] { "UDP :53", "TCP :53", "DoH /dns-query" },
                pipelineNodeCount = nodes.Count,
                discoveredScriptCount = scripts.Count,
                utcTime = DateTime.UtcNow
            });
        }
    }
}
