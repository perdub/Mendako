using System.Text.Json;
using Mendako.DTOs;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/pipeline")]
    public class PipelineController(
        GraphManager<DnsScript> graphManager,
        ScriptManager<DnsScript> scriptManager,
        DomainListStore? domainListStore = null,
        IpListStore? ipListStore = null,
        DnsClientStore? clientStore = null) : ControllerBase
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        private IReadOnlyList<string>? ResolvePropertyOptions(string source) => source switch
        {
            "DomainLists" => domainListStore?.GetAllListNames(),
            "IpLists" => ipListStore?.GetAllListNames(),
            "DnsClients" => clientStore?.GetAllClientNames(),
            _ => null,
        };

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

            return Ok(PipelineGraphMapper.ToGraphDto(currentGraph, ResolvePropertyOptions));
        }

        [HttpPut]
        public async Task<ActionResult<PipelineGraphDetailsDto>> Save(
            [FromBody] SavePipelineGraphRequest request,
            [FromQuery] string graph = "dns",
            [FromQuery] string? note = null,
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

                await graphManager.SaveGraphAsync(nextGraph, note, null, cancellationToken).ConfigureAwait(false);
                return Ok(PipelineGraphMapper.ToGraphDto(nextGraph, ResolvePropertyOptions));
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpGet("versions")]
        public async Task<ActionResult<PipelineGraphVersionsResponseDto>> GetVersions(
            [FromQuery] string graph = "dns",
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(graph))
            {
                return BadRequest(new ApiErrorDto("Graph name cannot be empty."));
            }

            var (activeVersionId, draftJson, versions) =
                await graphManager.GetVersionsAsync(graph, cancellationToken).ConfigureAwait(false);

            SavePipelineGraphRequest? draft = null;
            if (!string.IsNullOrWhiteSpace(draftJson))
            {
                try
                {
                    draft = JsonSerializer.Deserialize<SavePipelineGraphRequest>(draftJson, JsonOptions);
                }
                catch (JsonException)
                {
                    draft = null;
                }
            }

            var versionDtos = versions.Select(item => new PipelineGraphVersionDto(
                item.Version.Id,
                item.Version.VersionNumber,
                item.Version.GraphHash,
                item.Version.Note,
                item.Version.CreatedAtUtc,
                PipelineGraphMapper.ToGraphDto(item.Snapshot, ResolvePropertyOptions))).ToList();

            return Ok(new PipelineGraphVersionsResponseDto(activeVersionId, draft, versionDtos));
        }

        [HttpPut("draft")]
        public async Task<ActionResult> SaveDraft(
            [FromBody] SavePipelineGraphRequest request,
            [FromQuery] string graph = "dns",
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(graph))
            {
                return BadRequest(new ApiErrorDto("Graph name cannot be empty."));
            }

            try
            {
                var draftJson = JsonSerializer.Serialize(request, JsonOptions);
                await graphManager.SaveDraftAsync(graph, draftJson, cancellationToken).ConfigureAwait(false);
                return Ok(new { saved = true });
            }
            catch (InvalidOperationException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
        }

        [HttpDelete("draft")]
        public async Task<ActionResult> ClearDraft(
            [FromQuery] string graph = "dns",
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(graph))
            {
                return BadRequest(new ApiErrorDto("Graph name cannot be empty."));
            }

            await graphManager.ClearDraftAsync(graph, cancellationToken).ConfigureAwait(false);
            return NoContent();
        }

        [HttpPost("versions/{versionId:guid}/rollback")]
        public async Task<ActionResult<PipelineGraphDetailsDto>> Rollback(
            Guid versionId,
            [FromQuery] string graph = "dns",
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(graph))
            {
                return BadRequest(new ApiErrorDto("Graph name cannot be empty."));
            }

            try
            {
                var restored = await graphManager.RollbackToVersionAsync(graph, versionId, cancellationToken)
                    .ConfigureAwait(false);
                return Ok(PipelineGraphMapper.ToGraphDto(restored, ResolvePropertyOptions));
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
            catch (InvalidOperationException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPost("action")]
        public async Task<ActionResult<PipelineGraphDetailsDto>> InvokeNodeAction(
            [FromBody] NodeActionRequest request,
            [FromQuery] string graph = "dns",
            CancellationToken cancellationToken = default)
        {
            if (request is null
                || !request.NodeId.HasValue
                || request.NodeId.Value == Guid.Empty
                || string.IsNullOrWhiteSpace(request.Action))
            {
                return BadRequest(new ApiErrorDto("NodeId and Action are required."));
            }

            try
            {
                var targetGraphName = string.IsNullOrWhiteSpace(request.Graph) ? graph : request.Graph;
                var updated = await graphManager.InvokeNodeActionAsync(
                    targetGraphName,
                    request.NodeId.Value,
                    request.Action,
                    cancellationToken).ConfigureAwait(false);

                return Ok(PipelineGraphMapper.ToGraphDto(updated, ResolvePropertyOptions));
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPost("live-property")]
        public async Task<ActionResult<PipelineGraphDetailsDto>> SetLiveProperty(
            [FromBody] LivePropertyRequest request,
            [FromQuery] string graph = "dns",
            CancellationToken cancellationToken = default)
        {
            if (request is null
                || !request.NodeId.HasValue
                || request.NodeId.Value == Guid.Empty
                || string.IsNullOrWhiteSpace(request.Key)
                || request.Value is null)
            {
                return BadRequest(new ApiErrorDto("NodeId, Key, and Value are required."));
            }

            try
            {
                var targetGraphName = string.IsNullOrWhiteSpace(request.Graph) ? graph : request.Graph;
                var updated = await graphManager.SetLivePropertyAsync(
                    targetGraphName,
                    request.NodeId.Value,
                    request.Key,
                    request.Value,
                    cancellationToken).ConfigureAwait(false);

                return Ok(PipelineGraphMapper.ToGraphDto(updated, ResolvePropertyOptions));
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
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

        public sealed record LivePropertyRequest(Guid? NodeId, string? Key, string? Value, string? Graph = null);
    }
}
