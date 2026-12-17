global using AppContext = Mendako.AppContext;

using System.Net.Quic;
using System.Net.Security;
using Mendako;
using Mendako.Endpoints;
using Mendako.Middleware;
using Mendako.Repositories;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Mendako.Services.Ingress;
using Mendako.Utils;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var inMemoryLogStore = new InMemoryLogStore();
builder.Services.AddSingleton(inMemoryLogStore);
builder.Services.AddSingleton<DnsQueryLogStore>();
builder.Logging.AddProvider(new InMemoryLoggerProvider(inMemoryLogStore));

builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);

// Add services to the container.
builder.Services.AddSingleton<AppRuntimeInfo>();
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient();
builder.Services.ConfigureHttpClientDefaults(http =>
{
    http.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    });
});
builder.Services.AddControllers();
builder.Services.AddSingleton<IpLookupService>();
builder.Services.AddSingleton<ScriptCompiler>();
builder.Services.AddSingleton<ScriptLanguageService>();
builder.Services.AddSingleton<ScriptManager<DnsScript>>();
builder.Services.AddSingleton<GraphManager<DnsScript>>();
builder.Services.AddScoped<SettingsRepository>();
builder.Services.AddScoped<CertificateRepository>();
builder.Services.AddSingleton<AuthoritativeDnsStore>();
builder.Services.AddScoped<DnsZoneRepository>();
builder.Services.AddHostedServiceAsSingletone<DomainListStore>();
builder.Services.AddScoped<DomainListRepository>();
builder.Services.AddHostedServiceAsSingletone<DnsClientStore>();
builder.Services.AddScoped<DnsClientRepository>();
builder.Services.AddScoped<IngressRepository>();
builder.Services.AddHostedServiceAsSingletone<ProxyEdgeHostedService>();

builder.Services.AddDbContext<AppContext>();

builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<CertificateSecretProvider>();
builder.Services.AddHostedServiceAsSingletone<CertificateService>();
builder.Services.AddHostedServiceAsSingletone<NetworkInterfaceMonitorService>();
builder.Services.AddSingleton<AcmeService>();
builder.Services.AddSingleton<RuntimeMetricsState>();
builder.Services.AddHostedServiceAsSingletone<DnsListenService>();
builder.Services.AddHostedServiceAsSingletone<SystemMetricsService>();

var httpsPort = builder.Configuration.GetValue<int?>("WebServer:HttpsPort")
    ?? builder.Configuration.GetValue<int?>("ASPNETCORE_HTTPS_PORT")
    ?? 443;
var httpPort = builder.Configuration.GetValue<int?>("WebServer:HttpPort")
    ?? builder.Configuration.GetValue<int?>("ASPNETCORE_HTTP_PORT")
    ?? 80;

var useEdgeIngress = !builder.Configuration.GetValue<bool>("Ingress:Disable") && ProxyEdgeNative.TryProbeLibrary();
var kestrelHttpPort = builder.Configuration.GetValue<int?>("Ingress:KestrelHttpPort") ?? 5080;
var kestrelHttpsPort = builder.Configuration.GetValue<int?>("Ingress:KestrelHttpsPort") ?? 5443;
var kestrelUdsPath = builder.Configuration["Ingress:KestrelUdsPath"];

builder.Services.AddHttpsRedirection(options =>
{
    options.HttpsPort = httpsPort;
});

builder.WebHost.ConfigureKestrel((_, serverOptions) =>
{
    void ConfigureTls(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions listenOptions)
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
                var localIp = (context.Connection.LocalEndPoint as System.Net.IPEndPoint)?.Address;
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
        serverOptions.Listen(System.Net.IPAddress.Loopback, kestrelHttpPort, listenOptions =>
        {
            listenOptions.UseLoopbackProxyProtocol();
        });
        serverOptions.Listen(System.Net.IPAddress.Loopback, kestrelHttpsPort, listenOptions =>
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

var app = builder.Build();

app.Services.GetRequiredService<AppRuntimeInfo>();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
    await db.Database.MigrateAsync().ConfigureAwait(false);
}

await app.Services.GetRequiredService<AuthoritativeDnsStore>().ReloadAsync().ConfigureAwait(false);
await app.Services.GetRequiredService<RuntimeMetricsState>().InitializeAsync(app.Services).ConfigureAwait(false);
await app.Services.GetRequiredService<DomainListStore>().ReloadFromDbAsync(fetchExternalUrls: false).ConfigureAwait(false);
await app.Services.GetRequiredService<DnsClientStore>().ReloadFromDbAsync().ConfigureAwait(false);
await app.Services.GetRequiredService<ScriptCompiler>().LoadAllFromDbAsync(app.Services).ConfigureAwait(false);
app.Services.GetRequiredService<ScriptManager<DnsScript>>().FindAllPlugins();
await app.Services.GetRequiredService<AuthService>().InitializeAsync().ConfigureAwait(false);
await app.Services.GetRequiredService<CertificateService>().LoadOrCreateCertificateAsync().ConfigureAwait(false);
await app.Services.GetRequiredService<GraphManager<DnsScript>>().LoadFromDb().ConfigureAwait(false);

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

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapControllers();
app.MapScriptLanguageWebSocket();
app.MapLogsWebSocket();
app.MapDoH();
app.MapFallbackToFile("index.html");

await app.RunAsync();
