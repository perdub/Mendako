using Mendako.Dns;
using Mendako.Scripts;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using System.Reflection;

namespace Mendako.Endpoints
{
    public static class ApiEndpoints
    {
        public sealed record CompileScriptRequest(string Code);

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

            return app;
        }
    }
}
