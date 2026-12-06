global using AppContext = Mendako.AppContext;

using Mendako;
using Mendako.Dns;
using Mendako.Endpoints;
using Mendako.Repositories;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Mendako.Utils;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);

// Add services to the container.
builder.Services.AddRazorPages();

builder.Services.AddSingleton<ScriptCompiler>();
builder.Services.AddSingleton<ScriptManager<DnsScript>>();
builder.Services.AddSingleton<DnsRequestPipeline>();
builder.Services.AddScoped<SettingsRepository>();

builder.Services.AddDbContext<AppContext>();

builder.Services.AddHostedServiceAsSingletone<DnsListenService>();

var app = builder.Build();

app.Services.GetRequiredService<ScriptManager<DnsScript>>().FindAllPlugins();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetService<AppContext>();
    await db.Database.MigrateAsync().ConfigureAwait(false);
}

    // Configure the HTTP request pipeline.
    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error");
        // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
        app.UseHsts();
    }

app.UseHttpsRedirection();

app.UseRouting();


app.UseAuthorization();

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapStaticAssets();
app.MapRazorPages()
   .WithStaticAssets();

app.MapApi();
app.MapDoH();
app.MapFallbackToFile("index.html");

await app.RunAsync();
