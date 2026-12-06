using Mendako.Dns;
using Mendako.Scripts;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Microsoft.EntityFrameworkCore;
using System.Data;
using System.Reflection;

namespace Mendako.Endpoints
{
    public static class ApiEndpoints
    {
        public sealed record CompileScriptRequest(string Code);

        private static bool IsDebugMode(IWebHostEnvironment env)
        {
#if DEBUG
            return true;
#else
            return env.IsDevelopment();
#endif
        }

        public static IEndpointRouteBuilder MapApi(this IEndpointRouteBuilder app)
        {
            var api = app.MapGroup("/api");

            api.MapGet("/status", (DnsRequestPipeline pipeline, ScriptManager<DnsScript> scriptManager) =>
            {
                var nodes = pipeline.GetNodes();
                var scripts = scriptManager.GetScripts().ToList();

                return Results.Ok(new
                {
                    service = "Mendako DNS",
                    status = "running",
                    transports = new[] { "UDP :53", "TCP :53", "DoH /dns-query" },
                    pipelineNodeCount = nodes.Count,
                    discoveredScriptCount = scripts.Count,
                    utcTime = DateTime.UtcNow
                });
            });

            api.MapGet("/pipeline", (DnsRequestPipeline pipeline) =>
            {
                var nodes = pipeline.GetNodes().Select(node => new
                {
                    id = node.Id,
                    name = node.ScriptName(),
                    nextId = node.NextId,
                    properties = node.GetType()
                        .GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                        .Select(p => new { Prop = p, Attr = p.GetCustomAttribute<PropertyAttribute>() })
                        .Where(x => x.Attr is not null)
                        .Select(x => new
                        {
                            key = x.Prop.Name,
                            label = x.Attr!.Name ?? x.Prop.Name,
                            description = x.Attr.Description,
                            readOnly = x.Attr.ReadOnly,
                            value = x.Prop.GetValue(node)?.ToString()
                        })
                });

                return Results.Ok(nodes);
            });

            api.MapGet("/scripts", (ScriptManager<DnsScript> scriptManager) =>
            {
                var scripts = scriptManager.GetScripts().OrderBy(s => s).ToList();
                return Results.Ok(scripts);
            });

            api.MapPost("/scripts/compile", (CompileScriptRequest request, ScriptCompiler compiler, ScriptManager<DnsScript> scriptManager) =>
            {
                if (string.IsNullOrWhiteSpace(request.Code))
                {
                    return Results.BadRequest(new { success = false, error = "Script source cannot be empty." });
                }

                try
                {
                    var key = compiler.Build(request.Code);
                    var assembly = compiler.GetAssembly(key);
                    var compiledTypes = assembly.GetTypes()
                        .Where(t => typeof(DnsScript).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface)
                        .Select(t => t.FullName ?? t.Name)
                        .ToList();

                    scriptManager.FindAllPlugins();

                    return Results.Ok(new
                    {
                        success = true,
                        compiledTypes
                    });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new
                    {
                        success = false,
                        error = ex.Message
                    });
                }
            });

            api.MapGet("/debug/info", (IWebHostEnvironment env) =>
            {
                return Results.Ok(new { isDebug = IsDebugMode(env) });
            });

            api.MapGet("/debug/db", async (AppContext db, IWebHostEnvironment env, CancellationToken cancellationToken) =>
            {
                if (!IsDebugMode(env))
                {
                    return Results.NotFound();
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
                            var val = reader.IsDBNull(i) ? null : reader.GetValue(i);
                            row[columns[i]] = val;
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

                return Results.Ok(new { tables });
            });

            return app;
        }
    }
}
