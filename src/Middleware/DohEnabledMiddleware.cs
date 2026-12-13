using Mendako.Services;

namespace Mendako.Middleware
{
    public sealed class DohEnabledMiddleware(RequestDelegate next)
    {
        public async Task InvokeAsync(HttpContext context, DnsListenService dnsListenService)
        {
            if (context.Request.Path.StartsWithSegments("/dns-query", StringComparison.OrdinalIgnoreCase)
                && !dnsListenService.IsDohEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context).ConfigureAwait(false);
        }
    }
}
