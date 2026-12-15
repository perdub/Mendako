using Mendako.Services;

namespace Mendako.Middleware
{
    public sealed class DohEnabledMiddleware(RequestDelegate next)
    {
        public async Task InvokeAsync(HttpContext context, DnsListenService dnsListenService)
        {
            if (IsDohPath(context.Request.Path) && !dnsListenService.IsDohEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context).ConfigureAwait(false);
        }

        internal static bool IsDohPath(PathString path)
        {
            if (path.Equals("/dns-query", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var value = path.Value;
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            // Match single-segment client prefix: /{token}/dns-query
            if (!value.EndsWith("/dns-query", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var prefix = value[..^"/dns-query".Length].TrimStart('/');
            return prefix.Length > 0 && !prefix.Contains('/', StringComparison.Ordinal);
        }
    }
}
