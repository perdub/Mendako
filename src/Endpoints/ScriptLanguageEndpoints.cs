using Mendako.Scripts;

namespace Mendako.Endpoints
{
    public static class ScriptLanguageEndpoints
    {
        public static IEndpointRouteBuilder MapScriptLanguageWebSocket(this IEndpointRouteBuilder app)
        {
            // GET for HTTP/1.1 WebSocket upgrade; CONNECT for HTTP/2 (RFC 8441) and HTTP/3 (RFC 9220) WebSockets.
            app.MapMethods("/api/scripts/ws", ["GET", "CONNECT"], async (HttpContext context, ScriptLanguageService languageService) =>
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
