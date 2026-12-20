using System.Net;
using System.Net.Quic;
using System.Net.Security;
using Mendako.Controllers;
using Mendako.Endpoints;
using Mendako.Middleware;
using Mendako.Services;
using Mendako.Services.Ingress;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.StaticFiles;

namespace Mendako
{
    public static class MendakoServerExtensions
    {
        public static IServiceCollection AddMendakoWeb(
            this IServiceCollection services,
            IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);

            services.AddControllers()
                .AddApplicationPart(typeof(StatusController).Assembly);

            var httpsPort = configuration.GetValue<int?>("WebServer:HttpsPort")
                ?? configuration.GetValue<int?>("ASPNETCORE_HTTPS_PORT")
                ?? 443;

            services.AddHttpsRedirection(options =>
            {
                options.HttpsPort = httpsPort;
            });

            return services;
        }

        public static IWebHostBuilder ConfigureMendakoKestrel(
            this IWebHostBuilder webHost,
            IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(webHost);
            ArgumentNullException.ThrowIfNull(configuration);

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

        public static WebApplication MapMendakoWeb(this WebApplication app)
        {
            ArgumentNullException.ThrowIfNull(app);

            if (!app.Configuration.GetValue<bool>("WebServer:DisableHttpsRedirection"))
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

            app.Use(async (context, next) =>
            {
                if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                {
                    var rawPath = context.Request.Path.Value ?? string.Empty;
                    var normalizedPath = rawPath.Length > 1 ? rawPath.TrimEnd('/') : rawPath;
                    var isExcluded =
                        normalizedPath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(normalizedPath, "/api", StringComparison.OrdinalIgnoreCase)
                        || normalizedPath.StartsWith("/dns-query", StringComparison.OrdinalIgnoreCase)
                        || normalizedPath.StartsWith("/ws", StringComparison.OrdinalIgnoreCase)
                        || normalizedPath.StartsWith("/.well-known/", StringComparison.OrdinalIgnoreCase)
                        || normalizedPath.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase)
                        || Path.HasExtension(normalizedPath);

                    if (!isExcluded)
                    {
                        var authService = context.RequestServices.GetRequiredService<AuthService>();
                        if (!authService.IsConfigured)
                        {
                            await authService.InitializeAsync(context.RequestAborted).ConfigureAwait(false);
                        }

                        var isInitPath = string.Equals(normalizedPath, "/init", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(normalizedPath, "/setup", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(normalizedPath, "/signup", StringComparison.OrdinalIgnoreCase);
                        var isSignInPath = string.Equals(normalizedPath, "/singup", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(normalizedPath, "/login", StringComparison.OrdinalIgnoreCase);
                        var isRootPath = string.IsNullOrEmpty(normalizedPath) || normalizedPath == "/";

                        if (!authService.IsConfigured)
                        {
                            if (!isInitPath)
                            {
                                context.Response.Headers.CacheControl = "no-store";
                                context.Response.Redirect("/init", permanent: false);
                                return;
                            }
                        }
                        else
                        {
                            var authenticated = authService.ValidateSessionToken(
                                context.Request.Cookies[AuthService.SessionCookieName]);

                            if (!authenticated)
                            {
                                if (!isSignInPath)
                                {
                                    context.Response.Headers.CacheControl = "no-store";
                                    context.Response.Redirect("/singup", permanent: false);
                                    return;
                                }
                            }
                            else if (isRootPath || isInitPath || isSignInPath)
                            {
                                context.Response.Headers.CacheControl = "no-store";
                                context.Response.Redirect("/main", permanent: false);
                                return;
                            }
                        }
                    }
                }

                await next(context).ConfigureAwait(false);
            });

            app.UseDefaultFiles();

            var contentTypeProvider = new FileExtensionContentTypeProvider();
            contentTypeProvider.Mappings[".webmanifest"] = "application/manifest+json";

            var staticFileOptions = new StaticFileOptions
            {
                ContentTypeProvider = contentTypeProvider,
                OnPrepareResponse = ctx =>
                {
                    var path = ctx.Context.Request.Path.Value ?? string.Empty;
                    var fileName = ctx.File.Name;

                    if (string.Equals(fileName, "index.html", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fileName, "sw.js", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fileName, "manifest.webmanifest", StringComparison.OrdinalIgnoreCase)
                        || fileName.StartsWith("workbox-", StringComparison.OrdinalIgnoreCase))
                    {
                        // Forces ETag (If-None-Match) revalidation: 304 when unchanged, instant update after deploy.
                        ctx.Context.Response.Headers.CacheControl = "no-cache";
                    }
                    else if (path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                    }
                },
            };

            app.UseStaticFiles(staticFileOptions);

            app.MapControllers();
            app.MapScriptLanguageWebSocket();
            app.MapLogsWebSocket();
            app.MapDoH();
            app.MapFallbackToFile("index.html", new StaticFileOptions
            {
                OnPrepareResponse = ctx =>
                {
                    ctx.Context.Response.Headers.CacheControl = "no-cache";
                },
            });

            return app;
        }
    }
}
