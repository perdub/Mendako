using Mendako;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);

builder.Services.AddMendakoCore(builder.Logging);
builder.Services.AddMendakoWeb(builder.Configuration);
builder.WebHost.ConfigureMendakoKestrel(builder.Configuration);

var app = builder.Build();

await app.Services.InitializeMendakoCoreAsync().ConfigureAwait(false);
app.MapMendakoWeb();

await app.RunAsync();
