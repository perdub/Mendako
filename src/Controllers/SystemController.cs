using Mendako.Repositories;
using Mendako.Services;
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
