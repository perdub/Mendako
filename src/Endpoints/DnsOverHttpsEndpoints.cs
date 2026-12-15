using System.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Middleware;
using Mendako.Services;

namespace Mendako.Endpoints
{
    public static class DnsOverHttpsEndpoints
    {
        public static IEndpointRouteBuilder MapDoH(this IEndpointRouteBuilder app)
        {
            if (app is IApplicationBuilder appBuilder)
            {
                appBuilder.UseMiddleware<DohEnabledMiddleware>();
            }

            app.MapDnsOverHttps("/dns-query", async (query, context, cancellationToken) =>
            {
                var provider = context.RequestServices;
                var resolver = provider.GetRequiredService<DnsListenService>();
                var remoteIp = ResolveClientIp(context);
                var requestHost = ResolveRequestHost(context);

                return await resolver.ProcessMessage(
                    query,
                    new IPEndPoint(remoteIp, context.Connection.RemotePort),
                    requestHost,
                    requestToken: null,
                    cancellationToken).ConfigureAwait(false);
            });

            app.MapDnsOverHttps("/{clientToken}/dns-query", async (query, context, cancellationToken) =>
            {
                var provider = context.RequestServices;
                var resolver = provider.GetRequiredService<DnsListenService>();
                var remoteIp = ResolveClientIp(context);
                var requestHost = ResolveRequestHost(context);
                var clientToken = context.GetRouteValue("clientToken")?.ToString();

                return await resolver.ProcessMessage(
                    query,
                    new IPEndPoint(remoteIp, context.Connection.RemotePort),
                    requestHost,
                    clientToken,
                    cancellationToken).ConfigureAwait(false);
            });

            return app;
        }

        private static string? ResolveRequestHost(HttpContext context)
        {
            if (context.Request.Headers.TryGetValue("X-Forwarded-Host", out var forwardedHost))
            {
                var first = forwardedHost.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(first))
                {
                    return first;
                }
            }

            return context.Request.Host.HasValue ? context.Request.Host.Value : null;
        }

        private static IPAddress ResolveClientIp(HttpContext context)
        {
            var direct = context.Connection.RemoteIpAddress;
            if (direct is not null && !IPAddress.IsLoopback(direct))
            {
                return direct.IsIPv4MappedToIPv6 ? direct.MapToIPv4() : direct;
            }

            if (context.Request.Headers.TryGetValue("X-Real-IP", out var realIpHeader)
                && IPAddress.TryParse(realIpHeader.ToString().Trim(), out var parsedReal))
            {
                return parsedReal.IsIPv4MappedToIPv6 ? parsedReal.MapToIPv4() : parsedReal;
            }

            if (context.Request.Headers.TryGetValue("X-Forwarded-For", out var xffHeader))
            {
                var first = xffHeader.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(first) && IPAddress.TryParse(first, out var parsedXff))
                {
                    return parsedXff.IsIPv4MappedToIPv6 ? parsedXff.MapToIPv4() : parsedXff;
                }
            }

            return direct ?? IPAddress.Loopback;
        }
    }
}
