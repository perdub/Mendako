using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Data;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class DebugController(AppContext db, IWebHostEnvironment env) : ControllerBase
    {
        private bool IsDebugMode()
        {
#if DEBUG
            return true;
#else
            return env.IsDevelopment();
#endif
        }

        [HttpGet("info")]
        public IActionResult GetInfo()
        {
            return Ok(new { isDebug = IsDebugMode() });
        }

        [HttpGet("db")]
        public async Task<IActionResult> GetDatabase(CancellationToken cancellationToken)
        {
            if (!IsDebugMode())
            {
                return NotFound();
            }

            var connection = db.Database.GetDbConnection();
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            var tableNames = new List<string>();
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    tableNames.Add(reader.GetString(0));
                }
            }

            var tables = new List<object>();
            foreach (var tableName in tableNames)
            {
                var escaped = tableName.Replace("\"", "\"\"", StringComparison.Ordinal);
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = $"SELECT * FROM \"{escaped}\";";
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                var columns = new List<string>();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    columns.Add(reader.GetName(i));
                }

                var rows = new List<Dictionary<string, object?>>();
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        row[columns[i]] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    }
                    rows.Add(row);
                }

                tables.Add(new
                {
                    name = tableName,
                    columns,
                    rows
                });
            }

            return Ok(new { tables });
        }
    }
}
