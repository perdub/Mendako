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
            logger.LogWarning("Database reset requested. Deleting SQLite database and scheduling application stop.");

            SqliteConnection.ClearAllPools();
            await dbContext.Database.EnsureDeletedAsync(cancellationToken).ConfigureAwait(false);
            SqliteConnection.ClearAllPools();

            if (restart)
            {
                if (System.IO.File.Exists(AppPaths.CertificateSecretPath))
                {
                    System.IO.File.Delete(AppPaths.CertificateSecretPath);
                }

                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(350)).ConfigureAwait(false);
                    appLifetime.StopApplication();
                }, CancellationToken.None);
            }

            return Ok(new { reset = true, restarting = restart });
        }
    }
}
