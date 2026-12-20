using Mendako.Services;

namespace Mendako.Middleware
{
    public sealed class ApiAuthMiddleware(RequestDelegate next)
    {
        public async Task InvokeAsync(HttpContext context, AuthService authService)
        {
            var path = context.Request.Path;

            if (path.StartsWithSegments("/api/auth", StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments("/dns-query", StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments("/.well-known", StringComparison.OrdinalIgnoreCase))
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            if (path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments("/ws", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasValidSession(context, authService))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { error = "Unauthorized" }, context.RequestAborted)
                        .ConfigureAwait(false);
                    return;
                }

                await next(context).ConfigureAwait(false);
                return;
            }

            // Static assets and files with extensions (JS, CSS, icons, manifest, sw.js) are public.
            var rawPath = path.Value ?? string.Empty;
            if (path.StartsWithSegments("/assets", StringComparison.OrdinalIgnoreCase) || Path.HasExtension(rawPath))
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            if (!authService.IsConfigured)
            {
                await authService.InitializeAsync(context.RequestAborted).ConfigureAwait(false);
            }

            var normalized = rawPath.Length > 1 ? rawPath.TrimEnd('/') : rawPath;
            var isInit = IsInitPath(normalized);
            var isSignIn = IsSignInPath(normalized);
            var isRoot = string.IsNullOrEmpty(normalized) || string.Equals(normalized, "/", StringComparison.Ordinal);

            if (!authService.IsConfigured)
            {
                if (!isInit)
                {
                    RedirectNoStore(context, "/init");
                    return;
                }

                await next(context).ConfigureAwait(false);
                return;
            }

            if (!HasValidSession(context, authService))
            {
                if (!isSignIn)
                {
                    RedirectNoStore(context, "/singup");
                    return;
                }

                await next(context).ConfigureAwait(false);
                return;
            }

            if (isRoot || isInit || isSignIn)
            {
                RedirectNoStore(context, "/main");
                return;
            }

            await next(context).ConfigureAwait(false);
        }

        private static bool HasValidSession(HttpContext context, AuthService authService) =>
            authService.ValidateSessionToken(context.Request.Cookies[AuthService.SessionCookieName]);

        private static bool IsInitPath(string path) =>
            string.Equals(path, "/init", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, "/setup", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, "/signup", StringComparison.OrdinalIgnoreCase);

        private static bool IsSignInPath(string path) =>
            string.Equals(path, "/singup", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, "/login", StringComparison.OrdinalIgnoreCase);

        private static void RedirectNoStore(HttpContext context, string location)
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Redirect(location, permanent: false);
        }
    }
}
