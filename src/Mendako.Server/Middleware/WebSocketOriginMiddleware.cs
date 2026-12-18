namespace Mendako.Middleware
{
    /// <summary>
    /// Rejects cross-origin browser WebSocket handshakes to prevent cross-site WebSocket hijacking (CSWSH).
    /// </summary>
    public sealed class WebSocketOriginMiddleware(RequestDelegate next)
    {
        public async Task InvokeAsync(HttpContext context)
        {
            if (context.WebSockets.IsWebSocketRequest && !IsOriginAllowed(context))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(
                    new { error = "Forbidden WebSocket origin." },
                    context.RequestAborted).ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        }

        public static bool IsOriginAllowed(HttpContext context)
        {
            var originHeader = context.Request.Headers.Origin.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(originHeader))
            {
                return true;
            }

            if (!Uri.TryCreate(originHeader, UriKind.Absolute, out var originUri))
            {
                return false;
            }

            if (context.Request.IsHttps
                && !string.Equals(originUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var requestHost = context.Request.Host;
            if (!requestHost.HasValue
                || !string.Equals(originUri.Host, requestHost.Host, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var requestPort = requestHost.Port ?? (context.Request.IsHttps ? 443 : 80);
            var originPort = originUri.Port;
            return originPort == requestPort;
        }
    }
}
