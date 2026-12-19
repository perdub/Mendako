using Mendako.Utils;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/system")]
    public class SystemController(
        AppContext dbContext,
        IHostApplicationLifetime appLifetime,
        ILogger<SystemController> logger) : ControllerBase
    {
        [HttpPost("restart")]
        public IActionResult RestartHost([FromQuery] bool restart = true)
        {
            logger.LogWarning("Application restart requested.");

            if (restart)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(350)).ConfigureAwait(false);
                    appLifetime.StopApplication();
                }, CancellationToken.None);
            }

            return Ok(new { restarting = restart });
        }

        [HttpPost("reset")]
        public async Task<IActionResult> ResetDatabaseAndRestart(
            [FromQuery] bool restart = true,
            CancellationToken cancellationToken = default)
        {
            logger.LogWarning("Full factory reset requested. Clearing data directory '{DataDirectory}' and scheduling application stop.", AppPaths.DataDirectory);

            SqliteConnection.ClearAllPools();
            await dbContext.Database.EnsureDeletedAsync(cancellationToken).ConfigureAwait(false);
            SqliteConnection.ClearAllPools();

            ClearDataDirectoryContents(AppPaths.DataDirectory, logger);

            if (restart)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(350)).ConfigureAwait(false);
                    appLifetime.StopApplication();
                }, CancellationToken.None);
            }

            return Ok(new { reset = true, restarting = restart });
        }

        private static void ClearDataDirectoryContents(string dataDirectory, ILogger logger)
        {
            if (!Directory.Exists(dataDirectory))
            {
                return;
            }

            // Delete contents inside the mount point without deleting the directory itself
            // (so Docker volume/bind-mount targets remain intact).
            foreach (var entry in Directory.EnumerateFileSystemEntries(dataDirectory))
            {
                try
                {
                    if (Directory.Exists(entry))
                    {
                        Directory.Delete(entry, recursive: true);
                    }
                    else
                    {
                        System.IO.File.Delete(entry);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Failed to delete '{Entry}' during data directory reset.", entry);
                }
            }
        }
    }
}
