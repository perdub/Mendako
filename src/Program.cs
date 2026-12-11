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
builder.Services.AddControllers();
builder.Services.AddSingleton<ScriptCompiler>();
builder.Services.AddSingleton<ScriptManager<DnsScript>>();
builder.Services.AddSingleton<GraphManager<DnsScript>>();
builder.Services.AddScoped<SettingsRepository>();

builder.Services.AddDbContext<AppContext>();

builder.Services.AddHostedServiceAsSingletone<CertificateService>();
builder.Services.AddHostedServiceAsSingletone<NetworkInterfaceMonitorService>();
builder.Services.AddHostedServiceAsSingletone<DnsListenService>();

builder.WebHost.ConfigureKestrel((context, serverOptions) =>
{
    var httpsPort = context.Configuration.GetValue<int?>("WebServer:HttpsPort")
        ?? context.Configuration.GetValue<int?>("ASPNETCORE_HTTPS_PORT")
        ?? 8081;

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

app.Services.GetRequiredService<ScriptManager<DnsScript>>().FindAllPlugins();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetService<AppContext>();
    await db.Database.MigrateAsync().ConfigureAwait(false);
}

await app.Services.GetRequiredService<CertificateService>().LoadOrCreateCertificateAsync().ConfigureAwait(false);
await app.Services.GetRequiredService<GraphManager<DnsScript>>().LoadFromDb().ConfigureAwait(false);

app.UseRouting();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapControllers();
app.MapDoH();
app.MapFallbackToFile("index.html");

await app.RunAsync();
