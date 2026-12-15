using System.Reflection;
using Mendako.DTOs;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Mendako.Scripts.Source;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/scripts")]
    public class ScriptsController(
        AppContext db,
        ScriptCompiler compiler,
        ScriptManager<DnsScript> scriptManager,
        GraphManager<DnsScript> graphManager,
        DomainListStore? domainListStore = null,
        DnsClientStore? clientStore = null) : ControllerBase
    {
        private const string DefaultTemplate = """
            public class CustomDnsScript : DnsScript
            {
                [Property(Name = "Blocked Suffix", Description = "Domain suffix to block with NXDOMAIN")]
                public string BlockedSuffix { get; set; } = ".ads.example";

                public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
                {
                    if (dnsContext.NormalizedDomain.EndsWith(BlockedSuffix.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
                    {
                        dnsContext.Verdict = new FilterVerdict { IsBlocked = true };
                        dnsContext.Response = dnsContext.CreateResponse(ReturnCode.NxDomain);
                        return;
                    }

                    if (Next is not null)
                    {
                        await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            """;

        [HttpGet]
        public ActionResult<IReadOnlyList<string>> Get()
        {
            var scripts = scriptManager.GetScripts().OrderBy(s => s, StringComparer.Ordinal).ToList();
            return Ok(scripts);
        }

        [HttpGet("catalog")]
        public ActionResult<IReadOnlyList<ScriptDescriptorDto>> GetCatalog()
        {
            return Ok(PipelineGraphMapper.GetCatalog(
                scriptManager,
                source => source switch
                {
                    "DomainLists" => domainListStore?.GetAllListNames(),
                    "DnsClients" => clientStore?.GetAllClientNames(),
                    _ => null,
                }));
        }

        [HttpPost("compile")]
        public ActionResult<CompileScriptResponse> Compile([FromBody] CompileScriptRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Code))
            {
                return BadRequest(new CompileScriptResponse(false, Error: "Script source cannot be empty."));
            }

            try
            {
                var key = compiler.Build(request.Code);
                var assembly = compiler.GetAssembly(key);
                var compiledTypes = ExtractDnsScriptTypeNames(assembly);

                scriptManager.FindAllPlugins();

                return Ok(new CompileScriptResponse(true, CompiledTypes: compiledTypes));
            }
            catch (Exception ex)
            {
                return BadRequest(new CompileScriptResponse(false, Error: ex.Message));
            }
        }

        [HttpGet("sources")]
        public async Task<ActionResult<IReadOnlyList<ScriptSourceSummaryDto>>> GetSources(CancellationToken cancellationToken)
        {
            var sources = await db.LocalScriptSources
                .AsNoTracking()
                .Include(s => s.Versions)
                .OrderBy(s => s.ScriptName)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Ok(sources.Select(ToSummaryDto).ToList());
        }

        [HttpGet("sources/{id:guid}")]
        public async Task<ActionResult<ScriptSourceDetailsDto>> GetSource(Guid id, CancellationToken cancellationToken)
        {
            var source = await db.LocalScriptSources
                .AsNoTracking()
                .Include(s => s.Versions)
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                .ConfigureAwait(false);

            return source is null ? NotFound() : Ok(ToDetailsDto(source));
        }

        [HttpPost("sources")]
        public async Task<ActionResult<ScriptSourceDetailsDto>> CreateSource(
            [FromBody] CreateScriptSourceRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.ScriptName))
            {
                return BadRequest(new ApiErrorDto("ScriptName is required."));
            }

            var normalizedName = request.ScriptName.Trim();
            var duplicate = await db.ScriptSources
                .AnyAsync(s => s.ScriptName == normalizedName, cancellationToken)
                .ConfigureAwait(false);
            if (duplicate)
            {
                return Conflict(new ApiErrorDto($"Script '{normalizedName}' already exists."));
            }

            var entity = new LocalScriptSource
            {
                ScriptName = normalizedName,
                Description = request.Description?.Trim() ?? string.Empty,
                SourceCode = request.SourceCode ?? string.Empty,
                Enabled = true,
            };

            db.LocalScriptSources.Add(entity);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return CreatedAtAction(nameof(GetSource), new { id = entity.Id }, ToDetailsDto(entity));
        }

        [HttpPut("sources/{id:guid}")]
        public async Task<ActionResult<ScriptSourceDetailsDto>> UpdateDraft(
            Guid id,
            [FromBody] UpdateScriptDraftRequest request,
            CancellationToken cancellationToken)
        {
            var source = await db.LocalScriptSources
                .Include(s => s.Versions)
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (source is null)
            {
                return NotFound();
            }

            if (!string.IsNullOrWhiteSpace(request.ScriptName))
            {
                var trimmed = request.ScriptName.Trim();
                var clash = await db.ScriptSources
                    .AnyAsync(s => s.Id != id && s.ScriptName == trimmed, cancellationToken)
                    .ConfigureAwait(false);
                if (clash)
                {
                    return Conflict(new ApiErrorDto($"Script '{trimmed}' already exists."));
                }

                source.ScriptName = trimmed;
            }

            if (request.Description is not null)
            {
                source.Description = request.Description.Trim();
            }

            if (request.DraftCode is not null)
            {
                source.SourceCode = request.DraftCode;
            }

            var toggledState = request.Enabled.HasValue && request.Enabled.Value != source.Enabled;
            if (request.Enabled.HasValue)
            {
                source.Enabled = request.Enabled.Value;
            }

            source.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (toggledState)
            {
                await SyncEnabledStateAsync(source, cancellationToken).ConfigureAwait(false);
            }

            return Ok(ToDetailsDto(source));
        }

        [HttpPost("sources/{id:guid}/publish")]
        public async Task<ActionResult<PublishScriptResponse>> Publish(
            Guid id,
            [FromBody] PublishScriptRequest? request,
            CancellationToken cancellationToken)
        {
            var source = await db.LocalScriptSources
                .Include(s => s.Versions)
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (source is null)
            {
                return NotFound();
            }

            var codeToPublish = request?.Code ?? source.SourceCode;
            if (string.IsNullOrWhiteSpace(codeToPublish))
            {
                return BadRequest(new PublishScriptResponse(false, Error: "Script source cannot be empty."));
            }

            source.SourceCode = codeToPublish;
            source.UpdatedAtUtc = DateTime.UtcNow;

            try
            {
                var (assembly, hash, fromCache) = compiler.LoadOrReplaceScript(source.Id, codeToPublish, useCache: true);
                var nextNumber = source.Versions.Count == 0
                    ? 1
                    : source.Versions.Max(v => v.VersionNumber) + 1;

                var version = new ScriptVersion
                {
                    ScriptSourceId = source.Id,
                    VersionNumber = nextNumber,
                    SourceCode = codeToPublish,
                    ContentHash = hash,
                    Note = string.IsNullOrWhiteSpace(request?.Note) ? null : request.Note.Trim(),
                    CreatedAtUtc = DateTime.UtcNow,
                };

                db.ScriptVersions.Add(version);
                source.Versions.Add(version);
                source.ActiveVersionId = version.Id;
                source.Enabled = true;
                source.LastCompileError = null;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                await RefreshPluginsAndGraphsAsync(cancellationToken).ConfigureAwait(false);

                return Ok(new PublishScriptResponse(
                    true,
                    Version: ToVersionDto(version),
                    CompiledTypes: ExtractDnsScriptTypeNames(assembly),
                    FromCache: fromCache));
            }
            catch (Exception ex)
            {
                source.LastCompileError = ex.Message;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return BadRequest(new PublishScriptResponse(false, Error: ex.Message));
            }
        }

        [HttpPost("sources/{id:guid}/versions/{versionId:guid}/rollback")]
        public async Task<ActionResult<PublishScriptResponse>> Rollback(
            Guid id,
            Guid versionId,
            CancellationToken cancellationToken)
        {
            var source = await db.LocalScriptSources
                .Include(s => s.Versions)
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (source is null)
            {
                return NotFound();
            }

            var targetVersion = source.Versions.FirstOrDefault(v => v.Id == versionId);
            if (targetVersion is null)
            {
                return NotFound(new PublishScriptResponse(false, Error: "Requested script version was not found."));
            }

            try
            {
                var (assembly, _, fromCache) = compiler.LoadOrReplaceScript(source.Id, targetVersion.SourceCode, useCache: true);
                source.ActiveVersionId = targetVersion.Id;
                source.SourceCode = targetVersion.SourceCode;
                source.Enabled = true;
                source.LastCompileError = null;
                source.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                await RefreshPluginsAndGraphsAsync(cancellationToken).ConfigureAwait(false);

                return Ok(new PublishScriptResponse(
                    true,
                    Version: ToVersionDto(targetVersion),
                    CompiledTypes: ExtractDnsScriptTypeNames(assembly),
                    FromCache: fromCache));
            }
            catch (Exception ex)
            {
                source.LastCompileError = ex.Message;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return BadRequest(new PublishScriptResponse(false, Error: ex.Message));
            }
        }

        [HttpPost("sources/{id:guid}/unload")]
        public async Task<ActionResult<ScriptSourceDetailsDto>> UnloadSource(Guid id, CancellationToken cancellationToken)
        {
            var source = await db.LocalScriptSources
                .Include(s => s.Versions)
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (source is null)
            {
                return NotFound();
            }

            source.Enabled = false;
            source.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            compiler.UnloadScript(source.Id);
            await RefreshPluginsAndGraphsAsync(cancellationToken).ConfigureAwait(false);

            return Ok(ToDetailsDto(source));
        }

        [HttpDelete("sources/{id:guid}")]
        public async Task<ActionResult> DeleteSource(Guid id, CancellationToken cancellationToken)
        {
            var source = await db.LocalScriptSources
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (source is null)
            {
                return NotFound();
            }

            compiler.UnloadScript(source.Id);
            db.LocalScriptSources.Remove(source);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            await RefreshPluginsAndGraphsAsync(cancellationToken).ConfigureAwait(false);
            return NoContent();
        }

        private async Task SyncEnabledStateAsync(LocalScriptSource source, CancellationToken cancellationToken)
        {
            if (!source.Enabled)
            {
                compiler.UnloadScript(source.Id);
                await RefreshPluginsAndGraphsAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            var activeVersion = source.Versions.FirstOrDefault(v => v.Id == source.ActiveVersionId);
            if (activeVersion is not null)
            {
                compiler.LoadOrReplaceScript(source.Id, activeVersion.SourceCode, useCache: true);
                source.LastCompileError = null;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await RefreshPluginsAndGraphsAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task RefreshPluginsAndGraphsAsync(CancellationToken cancellationToken)
        {
            scriptManager.FindAllPlugins();
            await graphManager.LoadFromDb(cancellationToken).ConfigureAwait(false);
        }

        private static List<string> ExtractDnsScriptTypeNames(Assembly assembly)
        {
            return assembly.GetTypes()
                .Where(t => typeof(DnsScript).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface)
                .Select(t => t.FullName ?? t.Name)
                .ToList();
        }

        private static ScriptSourceSummaryDto ToSummaryDto(LocalScriptSource source)
        {
            var activeVersion = source.ActiveVersionId.HasValue
                ? source.Versions.FirstOrDefault(v => v.Id == source.ActiveVersionId.Value)
                : null;
            var hasDraftChanges = activeVersion is null
                || !string.Equals(source.SourceCode, activeVersion.SourceCode, StringComparison.Ordinal);

            return new ScriptSourceSummaryDto(
                source.Id,
                source.ScriptName,
                source.Description,
                source.Enabled,
                source.ActiveVersionId,
                activeVersion?.VersionNumber,
                source.LastCompileError,
                source.UpdatedAtUtc,
                hasDraftChanges);
        }

        private static ScriptSourceDetailsDto ToDetailsDto(LocalScriptSource source)
        {
            var activeVersion = source.ActiveVersionId.HasValue
                ? source.Versions.FirstOrDefault(v => v.Id == source.ActiveVersionId.Value)
                : null;

            return new ScriptSourceDetailsDto(
                source.Id,
                source.ScriptName,
                source.Description,
                source.Enabled,
                source.SourceCode,
                source.ActiveVersionId,
                activeVersion?.VersionNumber,
                source.LastCompileError,
                source.UpdatedAtUtc,
                source.Versions
                    .OrderByDescending(v => v.VersionNumber)
                    .Select(ToVersionDto)
                    .ToList());
        }

        private static ScriptVersionDto ToVersionDto(ScriptVersion version)
        {
            return new ScriptVersionDto(
                version.Id,
                version.VersionNumber,
                version.ContentHash,
                version.Note,
                version.CreatedAtUtc,
                version.SourceCode);
        }
    }
}
