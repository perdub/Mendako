using System.Net;
using System.Net.Quic;
using System.Net.Security;
using Mendako.Controllers;
using Mendako.Endpoints;
using Mendako.Middleware;
using Mendako.Services;
using Mendako.Services.Ingress;
using Mendako.Utils;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace Mendako
{
    public static class MendakoServerExtensions
    {
        public static IServiceCollection AddMendakoWeb(
            this IServiceCollection services,
            IConfiguration configuration,
            MendakoHostOptions? hostOptions = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);

            services.AddControllers()
                .AddApplicationPart(typeof(StatusController).Assembly);

            if (hostOptions?.DisableHttps != true)
            {
                var httpsPort = configuration.GetValue<int?>("WebServer:HttpsPort")
                    ?? configuration.GetValue<int?>("ASPNETCORE_HTTPS_PORT")
                    ?? 443;

                services.AddHttpsRedirection(options =>
                {
                    options.HttpsPort = httpsPort;
                });
            }

            return services;
        }

        public static IWebHostBuilder ConfigureMendakoKestrel(
            this IWebHostBuilder webHost,
            IConfiguration configuration,
            MendakoHostOptions? hostOptions = null)
        {
            ArgumentNullException.ThrowIfNull(webHost);
            ArgumentNullException.ThrowIfNull(configuration);

            if (hostOptions?.DisableHttps == true)
            {
                var port = hostOptions.WebHttpPortOverride
                    ?? configuration.GetValue<int?>("WebServer:HttpPort")
                    ?? 0;

                webHost.ConfigureKestrel((_, serverOptions) =>
                {
                    serverOptions.Listen(IPAddress.Loopback, port, listenOptions =>
                    {
                        listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                    });
                });

                return webHost;
            }

            var httpsPort = configuration.GetValue<int?>("WebServer:HttpsPort")
                ?? configuration.GetValue<int?>("ASPNETCORE_HTTPS_PORT")
                ?? 443;
            var httpPort = configuration.GetValue<int?>("WebServer:HttpPort")
                ?? configuration.GetValue<int?>("ASPNETCORE_HTTP_PORT")
                ?? 80;

            var useEdgeIngress = !configuration.GetValue<bool>("Ingress:Disable") && ProxyEdgeNative.TryProbeLibrary();
            var kestrelHttpPort = configuration.GetValue<int?>("Ingress:KestrelHttpPort") ?? 5080;
            var kestrelHttpsPort = configuration.GetValue<int?>("Ingress:KestrelHttpsPort") ?? 5443;
            var kestrelUdsPath = configuration["Ingress:KestrelUdsPath"];

            webHost.ConfigureKestrel((_, serverOptions) =>
            {
                void ConfigureTls(ListenOptions listenOptions)
                {
                    listenOptions.Protocols = !useEdgeIngress
                        && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                        && QuicListener.IsSupported
                        ? HttpProtocols.Http1AndHttp2AndHttp3
                        : HttpProtocols.Http1AndHttp2;

                    var certificateService = serverOptions.ApplicationServices.GetRequiredService<CertificateService>();
                    listenOptions.UseHttps(new TlsHandshakeCallbackOptions
                    {
                        OnConnection = context =>
                        {
                            var localIp = (context.Connection.LocalEndPoint as IPEndPoint)?.Address;
                            var sslContext = certificateService.SelectCertificateContext(context.ClientHelloInfo.ServerName, localIp);
                            return ValueTask.FromResult(new SslServerAuthenticationOptions
                            {
                                ServerCertificateContext = sslContext,
                            });
                        },
                    });
                }

                if (useEdgeIngress)
                {
                    serverOptions.Listen(IPAddress.Loopback, kestrelHttpPort, listenOptions =>
                    {
                        listenOptions.UseLoopbackProxyProtocol();
                    });
                    serverOptions.Listen(IPAddress.Loopback, kestrelHttpsPort, listenOptions =>
                    {
                        listenOptions.UseLoopbackProxyProtocol();
                        ConfigureTls(listenOptions);
                    });

                    if (!OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(kestrelUdsPath))
                    {
                        var dir = Path.GetDirectoryName(kestrelUdsPath);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }
                        if (File.Exists(kestrelUdsPath))
                        {
                            File.Delete(kestrelUdsPath);
                        }
                        serverOptions.ListenUnixSocket(kestrelUdsPath, listenOptions =>
                        {
                            listenOptions.UseLoopbackProxyProtocol();
                        });
                    }
                }
                else
                {
                    serverOptions.ListenAnyIP(httpPort);
                    serverOptions.ListenAnyIP(httpsPort, ConfigureTls);
                }
            });

            return webHost;
        }

        public static WebApplication MapMendakoWeb(
            this WebApplication app,
            MendakoHostOptions? hostOptions = null)
        {
            ArgumentNullException.ThrowIfNull(app);

            var disableHttps = hostOptions?.DisableHttps == true;

            if (!disableHttps && !app.Configuration.GetValue<bool>("WebServer:DisableHttpsRedirection"))
            {
                app.UseWhen(
                    context => !context.Request.Path.StartsWithSegments("/.well-known/acme-challenge", StringComparison.OrdinalIgnoreCase),
                    branch => branch.UseHttpsRedirection());
            }

            app.UseRouting();
            app.UseMiddleware<WebSocketOriginMiddleware>();
            app.UseWebSockets(new WebSocketOptions
            {
                KeepAliveInterval = TimeSpan.FromSeconds(30),
                KeepAliveTimeout = TimeSpan.FromSeconds(15),
            });

            app.UseMiddleware<ApiAuthMiddleware>();

            app.UseDefaultFiles();
            app.UseStaticFiles();

            app.MapControllers();
            app.MapScriptLanguageWebSocket();
            app.MapLogsWebSocket();
            if (hostOptions?.PlainDnsOnly != true)
            {
                app.MapDoH();
            }
            app.MapFallbackToFile("index.html");

            return app;
        }
    }
}
