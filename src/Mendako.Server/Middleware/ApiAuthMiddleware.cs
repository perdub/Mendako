using Mendako.Services;
using Mendako.Utils;

namespace Mendako.Middleware
{
    public sealed class ApiAuthMiddleware(RequestDelegate next)
    {
        public async Task InvokeAsync(
            HttpContext context,
            AuthService authService,
            MendakoHostOptions? hostOptions = null)
        {
            if (hostOptions?.DisableAuth == true)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            var path = context.Request.Path;
            if (path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
                && !path.StartsWithSegments("/api/auth", StringComparison.OrdinalIgnoreCase))
            {
                var token = context.Request.Cookies[AuthService.SessionCookieName];
                if (!authService.ValidateSessionToken(token))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { error = "Unauthorized" }, context.RequestAborted)
                        .ConfigureAwait(false);
                    return;
                }
            }

            await next(context).ConfigureAwait(false);
        }
    }
}
