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
using Mendako.Utils;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var inMemoryLogStore = new InMemoryLogStore();
builder.Services.AddSingleton(inMemoryLogStore);
builder.Logging.AddProvider(new InMemoryLoggerProvider(inMemoryLogStore));

builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);

// Add services to the container.
builder.Services.AddSingleton<AppRuntimeInfo>();
builder.Services.AddHttpClient();
builder.Services.AddControllers();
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

builder.Services.AddDbContext<AppContext>();

builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<CertificateSecretProvider>();
builder.Services.AddHostedServiceAsSingletone<CertificateService>();
builder.Services.AddHostedServiceAsSingletone<NetworkInterfaceMonitorService>();
builder.Services.AddSingleton<AcmeService>();
builder.Services.AddHostedServiceAsSingletone<DnsListenService>();

var httpsPort = builder.Configuration.GetValue<int?>("WebServer:HttpsPort")
    ?? builder.Configuration.GetValue<int?>("ASPNETCORE_HTTPS_PORT")
    ?? 443;
var httpPort = builder.Configuration.GetValue<int?>("WebServer:HttpPort")
    ?? builder.Configuration.GetValue<int?>("ASPNETCORE_HTTP_PORT")
    ?? 80;

builder.Services.AddHttpsRedirection(options =>
{
    options.HttpsPort = httpsPort;
});

builder.WebHost.ConfigureKestrel((_, serverOptions) =>
{
    serverOptions.ListenAnyIP(httpPort);
    serverOptions.ListenAnyIP(httpsPort, listenOptions =>
    {
        listenOptions.Protocols = (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            && QuicListener.IsSupported
            ? HttpProtocols.Http1AndHttp2AndHttp3
            : HttpProtocols.Http1AndHttp2;

        var certificateService = serverOptions.ApplicationServices.GetRequiredService<CertificateService>();
        listenOptions.UseHttps(new TlsHandshakeCallbackOptions
        {
            OnConnection = context =>
            {
                var sslContext = certificateService.SelectCertificateContext(context.ClientHelloInfo.ServerName);
                return ValueTask.FromResult(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = sslContext,
                });
            },
        });
    });
});

var app = builder.Build();

app.Services.GetRequiredService<AppRuntimeInfo>();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
    await db.Database.MigrateAsync().ConfigureAwait(false);
}

await app.Services.GetRequiredService<AuthoritativeDnsStore>().ReloadAsync().ConfigureAwait(false);
await app.Services.GetRequiredService<DomainListStore>().ReloadFromDbAsync(fetchExternalUrls: false).ConfigureAwait(false);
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
