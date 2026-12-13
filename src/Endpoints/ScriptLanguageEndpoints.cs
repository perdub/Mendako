using Mendako.Scripts;

namespace Mendako.Endpoints
{
    public static class ScriptLanguageEndpoints
    {
        public static IEndpointRouteBuilder MapScriptLanguageWebSocket(this IEndpointRouteBuilder app)
        {
            app.MapGet("/api/scripts/ws", async (HttpContext context, ScriptLanguageService languageService) =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                await ScriptWebSocketHandler.HandleAsync(socket, languageService, context.RequestAborted)
                    .ConfigureAwait(false);
            });

            return app;
        }
    }
}
