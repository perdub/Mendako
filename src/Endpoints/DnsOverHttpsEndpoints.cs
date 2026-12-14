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
                var remoteIp = context.Connection.RemoteIpAddress ?? IPAddress.Loopback;

                return await resolver.ProcessMessage(
                    query,
                    new IPEndPoint(remoteIp, context.Connection.RemotePort),
                    cancellationToken).ConfigureAwait(false);
            });

            return app;
        }
    }
}
