using Mendako.DTOs;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/pipeline")]
    public class PipelineController(
        GraphManager<DnsScript> graphManager,
        ScriptManager<DnsScript> scriptManager) : ControllerBase
    {
        [HttpGet]
        public ActionResult<PipelineGraphDetailsDto> Get([FromQuery] string graph = "dns")
        {
            var currentGraph = graphManager.GetGraph(graph);
            if (currentGraph is null)
            {
                if (!string.Equals(graph, GraphManager<DnsScript>.DefaultGraphName, StringComparison.Ordinal))
                {
                    return NotFound();
                }

                currentGraph = graphManager.CurrentGraph;
            }

            return Ok(PipelineGraphMapper.ToGraphDto(currentGraph));
        }

        [HttpPut]
        public async Task<ActionResult<PipelineGraphDetailsDto>> Save(
            [FromBody] SavePipelineGraphRequest request,
            [FromQuery] string graph = "dns",
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(graph))
            {
                return BadRequest(new ApiErrorDto("Graph name cannot be empty."));
            }

            var existing = graphManager.GetGraph(graph);

            try
            {
                var nextGraph = PipelineGraphMapper.FromSaveRequest(
                    graph,
                    existing?.Id,
                    request,
                    scriptManager);

                await graphManager.SaveGraphAsync(nextGraph, cancellationToken).ConfigureAwait(false);
                return Ok(PipelineGraphMapper.ToGraphDto(nextGraph));
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpGet("graphs")]
        public async Task<ActionResult<IReadOnlyList<PipelineGraphDto>>> GetGraphs(CancellationToken cancellationToken)
        {
            var graphs = await graphManager.GetAllGraphsAsync(cancellationToken).ConfigureAwait(false);
            var result = graphs
                .Select(g => new PipelineGraphDto(g.Id, g.Name, g.ScriptType, g.NodeCount, g.UpdatedAtUtc))
                .ToList();

            return Ok(result);
        }
    }
}
