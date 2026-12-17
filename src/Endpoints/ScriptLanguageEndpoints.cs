using System.Runtime.CompilerServices;
using Mendako.Scripts;

namespace Mendako.Endpoints
{
    public static class ScriptLanguageEndpoints
    {
        public static IEndpointRouteBuilder MapScriptLanguageWebSocket(this IEndpointRouteBuilder app)
        {
            // GET for HTTP/1.1 WebSocket upgrade; CONNECT for HTTP/2 (RFC 8441) and HTTP/3 (RFC 9220) WebSockets.
            app.MapMethods("/api/scripts/ws", ["GET", "CONNECT"], static (HttpContext context) =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return Task.CompletedTask;
                }

                return HandleSocketAsync(context);
            });

            return app;
        }

        // Keep ScriptLanguageService/Roslyn workspaces out of startup route metadata binding so they load lazily on first editor WS session.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task HandleSocketAsync(HttpContext context)
        {
            var languageService = context.RequestServices.GetRequiredService<ScriptLanguageService>();
            using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            await ScriptWebSocketHandler.HandleAsync(socket, languageService, context.RequestAborted)
                .ConfigureAwait(false);
        }
    }
}
