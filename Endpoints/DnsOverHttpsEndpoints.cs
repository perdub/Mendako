using ARSoft.Tools.Net.Dns;
using Mendako.Services;

namespace Mendako.Endpoints
{
    public static class DnsOverHttpsEndpoints
    {
        public static IEndpointRouteBuilder MapDoH(this IEndpointRouteBuilder app)
        {
            app.MapDnsOverHttps("/dns-query", async (query, context, cancellationToken) =>
            {
                var provider = context.RequestServices;

                var resolver = provider.GetService<DnsListenService>();

                return await resolver.ProcessMessage(query, 
                    new System.Net.IPEndPoint(context.Connection.RemoteIpAddress, context.Connection.RemotePort))
                .ConfigureAwait(false);
            });

            return app;
        }
    }
}
