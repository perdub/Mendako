using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Mendako.DTOs;
using Mendako.Models;
using Mendako.Scripts;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Mendako.Utils;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Services
{
    public sealed class JobSchedulerHostedService(
        IServiceProvider serviceProvider,
        ScriptManager<ScheduledScript> scriptManager,
        ILogger<JobSchedulerHostedService> logger) : BackgroundService
    {
        private readonly ConcurrentDictionary<Guid, byte> _runningJobs = new();

        public bool IsRunning(Guid jobId) => _runningJobs.ContainsKey(jobId);

        public IReadOnlyList<ScheduledScriptDescriptorDto> GetAvailableScripts()
        {
            scriptManager.FindAllPlugins();
            var result = new List<ScheduledScriptDescriptorDto>();
            foreach (var fullName in scriptManager.GetScripts().OrderBy(n => n, StringComparer.Ordinal))
            {
                var type = scriptManager.GetScriptType(fullName);
                var attr = type?.GetCustomAttribute<ScriptNodeAttribute>();
                result.Add(new ScheduledScriptDescriptorDto(
                    fullName,
                    string.IsNullOrWhiteSpace(attr?.Name) ? type?.Name ?? fullName : attr.Name,
                    attr?.Description ?? string.Empty,
                    string.IsNullOrWhiteSpace(attr?.Category) ? "Scheduled Jobs" : attr.Category));
            }

            return result;
        }

        public async Task<(bool Started, string? Error)> TriggerNowAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppContext>();
            var job = await db.ScheduledJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
            if (job is null)
            {
                return (false, $"Scheduled job '{jobId}' not found.");
            }

            if (!_runningJobs.TryAdd(jobId, 0))
            {
                return (false, "Job is already running.");
            }

            _ = Task.Run(() => ExecuteJobCoreAsync(jobId, updateNextRun: false), CancellationToken.None);
            return (true, null);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Initial NextRunAtUtc backfill after startup
            try
            {
                await InitializeNextRunsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to initialize scheduled job next run timestamps.");
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken).ConfigureAwait(false);
                    await DispatchDueJobsAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Scheduled job dispatcher iteration failed.");
                }
            }
        }

        private async Task InitializeNextRunsAsync(CancellationToken cancellationToken)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppContext>();
            var jobs = await db.ScheduledJobs.Where(j => j.Enabled).ToListAsync(cancellationToken).ConfigureAwait(false);
            var now = DateTime.UtcNow;
            var changed = false;

            foreach (var job in jobs)
            {
                if (!job.NextRunAtUtc.HasValue && CronSchedule.TryParse(job.CronExpression, out var cron, out _))
                {
                    job.NextRunAtUtc = cron!.GetNextOccurrenceUtc(now);
                    changed = true;
                }
            }

            if (changed)
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task DispatchDueJobsAsync(CancellationToken cancellationToken)
        {
            var now = DateTime.UtcNow;
            List<ScheduledJob> dueJobs;

            await using (var scope = serviceProvider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                dueJobs = await db.ScheduledJobs
                    .AsNoTracking()
                    .Where(j => j.Enabled && j.NextRunAtUtc.HasValue && j.NextRunAtUtc <= now)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            foreach (var job in dueJobs)
            {
                if (_runningJobs.TryAdd(job.Id, 0))
                {
                    _ = Task.Run(() => ExecuteJobCoreAsync(job.Id, updateNextRun: true), CancellationToken.None);
                }
            }
        }

        private async Task ExecuteJobCoreAsync(Guid jobId, bool updateNextRun)
        {
            var sw = Stopwatch.StartNew();
            var startedAt = DateTime.UtcNow;
            string status = "OK";
            string? error = null;
            DateTime? nextRun = null;

            try
            {
                string scriptName;
                string cronExpr;
                int timeoutSeconds;

                await using (var scope = serviceProvider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    var job = await db.ScheduledJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId).ConfigureAwait(false);
                    if (job is null)
                    {
                        return;
                    }

                    scriptName = job.ScriptName;
                    cronExpr = job.CronExpression;
                    timeoutSeconds = Math.Clamp(job.TimeoutSeconds, 5, 3600);
                }

                if (updateNextRun && CronSchedule.TryParse(cronExpr, out var cron, out _))
                {
                    nextRun = cron!.GetNextOccurrenceUtc(DateTime.UtcNow);
                }

                scriptManager.FindAllPlugins();
                using var instance = scriptManager.GetScriptInstance(scriptName);
                await instance.Init().ConfigureAwait(false);

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
                await instance.ExecuteAsync(cts.Token).ConfigureAwait(false);
                logger.LogInformation("Scheduled job {JobId} ({ScriptName}) finished in {ElapsedMs} ms.", jobId, scriptName, sw.ElapsedMilliseconds);
            }
            catch (OperationCanceledException)
            {
                status = "Timeout";
                error = "Job execution exceeded timeout.";
                logger.LogWarning("Scheduled job {JobId} timed out after {ElapsedMs} ms.", jobId, sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                status = "Error";
                error = ex.Message;
                logger.LogError(ex, "Scheduled job {JobId} failed after {ElapsedMs} ms.", jobId, sw.ElapsedMilliseconds);
            }
            finally
            {
                sw.Stop();
                try
                {
                    await using var scope = serviceProvider.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    var entity = await db.ScheduledJobs.FirstOrDefaultAsync(j => j.Id == jobId).ConfigureAwait(false);
                    if (entity is not null)
                    {
                        entity.LastRunAtUtc = startedAt;
                        entity.LastDurationMs = sw.ElapsedMilliseconds;
                        entity.LastStatus = status;
                        entity.LastError = error;
                        entity.RunCount++;
                        if (updateNextRun && entity.Enabled)
                        {
                            entity.NextRunAtUtc = nextRun ?? (CronSchedule.TryParse(entity.CronExpression, out var c, out _)
                                ? c!.GetNextOccurrenceUtc(DateTime.UtcNow)
                                : null);
                        }

                        entity.UpdatedAtUtc = DateTime.UtcNow;
                        await db.SaveChangesAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to persist execution status for scheduled job {JobId}.", jobId);
                }

                _runningJobs.TryRemove(jobId, out _);
            }
        }
    }
}
