global using AppContext = Mendako.AppContext;

using Mendako;
using Mendako.Endpoints;
using Mendako.Repositories;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Mendako.Utils;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var inMemoryLogStore = new InMemoryLogStore();
builder.Services.AddSingleton(inMemoryLogStore);
builder.Logging.AddProvider(new InMemoryLoggerProvider(inMemoryLogStore));

builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);

// Add services to the container.
builder.Services.AddSingleton<AppRuntimeInfo>();
builder.Services.AddControllers();
builder.Services.AddSingleton<ScriptCompiler>();
builder.Services.AddSingleton<ScriptManager<DnsScript>>();
builder.Services.AddSingleton<GraphManager<DnsScript>>();
builder.Services.AddScoped<SettingsRepository>();
builder.Services.AddScoped<CertificateRepository>();

builder.Services.AddDbContext<AppContext>();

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
        listenOptions.UseHttps(httpsOptions =>
        {
            var certificateService = serverOptions.ApplicationServices.GetRequiredService<CertificateService>();
            httpsOptions.ServerCertificateSelector = certificateService.SelectCertificate;
        });
    });
});

var app = builder.Build();

app.Services.GetRequiredService<AppRuntimeInfo>();
app.Services.GetRequiredService<ScriptManager<DnsScript>>().FindAllPlugins();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
    await db.Database.MigrateAsync().ConfigureAwait(false);
}

await app.Services.GetRequiredService<CertificateService>().LoadOrCreateCertificateAsync().ConfigureAwait(false);
await app.Services.GetRequiredService<GraphManager<DnsScript>>().LoadFromDb().ConfigureAwait(false);

app.UseWhen(
    context => !context.Request.Path.StartsWithSegments("/.well-known/acme-challenge", StringComparison.OrdinalIgnoreCase),
    branch => branch.UseHttpsRedirection());
app.UseRouting();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapControllers();
app.MapDoH();
app.MapFallbackToFile("index.html");

await app.RunAsync();
