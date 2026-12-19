using Mendako.DTOs;
using Mendako.Models;
using Mendako.Services;
using Mendako.Utils;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/jobs")]
    public class JobsController(
        AppContext db,
        JobSchedulerHostedService scheduler) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<IReadOnlyList<ScheduledJobDto>>> GetAll(CancellationToken cancellationToken)
        {
            var jobs = await db.ScheduledJobs
                .AsNoTracking()
                .OrderBy(j => j.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Ok(jobs.Select(ToDto).ToList());
        }

        [HttpGet("scripts")]
        public ActionResult<IReadOnlyList<ScheduledScriptDescriptorDto>> GetScripts()
        {
            return Ok(scheduler.GetAvailableScripts());
        }

        [HttpPost]
        public async Task<ActionResult<ScheduledJobDto>> Create(
            [FromBody] UpsertScheduledJobRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return BadRequest(new ApiErrorDto("Job name is required."));
            }

            if (string.IsNullOrWhiteSpace(request.ScriptName))
            {
                return BadRequest(new ApiErrorDto("Script name is required."));
            }

            if (!CronSchedule.TryParse(request.CronExpression, out var cron, out var cronError))
            {
                return BadRequest(new ApiErrorDto(cronError ?? "Invalid cron expression."));
            }

            var name = request.Name.Trim();
            var exists = await db.ScheduledJobs
                .AnyAsync(j => j.Name.ToLower() == name.ToLower(), cancellationToken)
                .ConfigureAwait(false);
            if (exists)
            {
                return BadRequest(new ApiErrorDto($"Scheduled job '{name}' already exists."));
            }

            var entity = new ScheduledJob
            {
                Name = name,
                Description = request.Description?.Trim() ?? string.Empty,
                ScriptName = request.ScriptName.Trim(),
                CronExpression = cron!.Expression,
                Enabled = request.Enabled,
                TimeoutSeconds = Math.Clamp(request.TimeoutSeconds, 5, 3600),
                NextRunAtUtc = request.Enabled ? cron.GetNextOccurrenceUtc(DateTime.UtcNow) : null,
                UpdatedAtUtc = DateTime.UtcNow,
            };

            await db.ScheduledJobs.AddAsync(entity, cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return Ok(ToDto(entity));
        }

        [HttpPut("{jobId:guid}")]
        public async Task<ActionResult<ScheduledJobDto>> Update(
            Guid jobId,
            [FromBody] UpsertScheduledJobRequest request,
            CancellationToken cancellationToken)
        {
            var entity = await db.ScheduledJobs
                .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
                .ConfigureAwait(false);
            if (entity is null)
            {
                return NotFound(new ApiErrorDto($"Scheduled job '{jobId}' not found."));
            }

            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return BadRequest(new ApiErrorDto("Job name is required."));
            }

            if (string.IsNullOrWhiteSpace(request.ScriptName))
            {
                return BadRequest(new ApiErrorDto("Script name is required."));
            }

            if (!CronSchedule.TryParse(request.CronExpression, out var cron, out var cronError))
            {
                return BadRequest(new ApiErrorDto(cronError ?? "Invalid cron expression."));
            }

            var name = request.Name.Trim();
            var dup = await db.ScheduledJobs
                .AnyAsync(j => j.Id != jobId && j.Name.ToLower() == name.ToLower(), cancellationToken)
                .ConfigureAwait(false);
            if (dup)
            {
                return BadRequest(new ApiErrorDto($"Scheduled job '{name}' already exists."));
            }

            entity.Name = name;
            entity.Description = request.Description?.Trim() ?? string.Empty;
            entity.ScriptName = request.ScriptName.Trim();
            entity.CronExpression = cron!.Expression;
            entity.Enabled = request.Enabled;
            entity.TimeoutSeconds = Math.Clamp(request.TimeoutSeconds, 5, 3600);
            entity.NextRunAtUtc = request.Enabled ? cron.GetNextOccurrenceUtc(DateTime.UtcNow) : null;
            entity.UpdatedAtUtc = DateTime.UtcNow;

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return Ok(ToDto(entity));
        }

        [HttpDelete("{jobId:guid}")]
        public async Task<ActionResult> Delete(Guid jobId, CancellationToken cancellationToken)
        {
            var entity = await db.ScheduledJobs
                .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
                .ConfigureAwait(false);
            if (entity is null)
            {
                return NotFound(new ApiErrorDto($"Scheduled job '{jobId}' not found."));
            }

            db.ScheduledJobs.Remove(entity);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return NoContent();
        }

        [HttpPost("{jobId:guid}/run")]
        public async Task<ActionResult> RunNow(Guid jobId, CancellationToken cancellationToken)
        {
            var (started, error) = await scheduler.TriggerNowAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (!started)
            {
                return BadRequest(new ApiErrorDto(error ?? "Failed to start job."));
            }

            return Ok(new { started = true });
        }

        private ScheduledJobDto ToDto(ScheduledJob j) => new(
            j.Id,
            j.Name,
            j.Description,
            j.ScriptName,
            j.CronExpression,
            j.Enabled,
            j.TimeoutSeconds,
            j.LastRunAtUtc,
            j.NextRunAtUtc,
            j.LastDurationMs,
            j.LastStatus,
            j.LastError,
            j.RunCount,
            scheduler.IsRunning(j.Id),
            j.UpdatedAtUtc);
    }
}
