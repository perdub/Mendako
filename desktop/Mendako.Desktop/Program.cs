using System.Drawing;
using System.Runtime.Versioning;
using Mendako.Desktop.Services;
using Mendako.Utils;
using Photino.NET;

namespace Mendako.Desktop
{
    internal static class Program
    {
        [STAThread]
        [SupportedOSPlatform("windows")]
        private static void Main(string[] args)
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);

            var webRootPath = Path.Combine(System.AppContext.BaseDirectory, "wwwroot");
            var hostOptions = new MendakoHostOptions
            {
                Mode = MendakoHostMode.Desktop,
                DisableAuth = true,
                DisableHttps = true,
                PlainDnsOnly = true,
                WebHttpPortOverride = 0, // Bind ephemeral free loopback port on 127.0.0.1
            };

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = args,
                ContentRootPath = System.AppContext.BaseDirectory,
                WebRootPath = webRootPath,
            });

            builder.Configuration.AddEnvironmentVariables();
            builder.Configuration.AddCommandLine(args);

            builder.Services.AddMendakoCore(builder.Logging, hostOptions);
            builder.Services.AddSingleton<IDesktopDnsManager, WindowsDnsAdapterManager>();
            builder.Services.AddMendakoWeb(builder.Configuration, hostOptions);
            builder.WebHost.ConfigureMendakoKestrel(builder.Configuration, hostOptions);

            var app = builder.Build();
            app.Services.InitializeMendakoCoreAsync().GetAwaiter().GetResult();
            app.MapMendakoWeb(hostOptions);

            var dnsManager = app.Services.GetRequiredService<IDesktopDnsManager>();
            dnsManager.RestoreOnStartupIfBackedUpAsync().GetAwaiter().GetResult();

            app.StartAsync().GetAwaiter().GetResult();

            var addresses = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()?
                .Addresses;

            var serverUrl = addresses?.FirstOrDefault(a => a.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                ?? "http://127.0.0.1:5080";

            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try
                {
                    dnsManager.RestoreDnsAsync().GetAwaiter().GetResult();
                }
                catch
                {
                    // Best-effort safety rollback on unexpected exit
                }
            };

            var window = new PhotinoWindow()
                .SetTitle("Mendako DNS")
                .SetUseOsDefaultSize(false)
                .SetSize(new Size(1320, 860))
                .SetMinSize(960, 640)
                .Center()
                .SetDevToolsEnabled(false);

            window.WindowClosing += (_, _) =>
            {
                try
                {
                    dnsManager.RestoreDnsAsync().GetAwaiter().GetResult();
                }
                catch
                {
                    // Ignore restore failures during shutdown
                }

                return false;
            };

            window.Load(serverUrl);
            window.WaitForClose();

            try
            {
                dnsManager.RestoreDnsAsync().GetAwaiter().GetResult();
            }
            catch
            {
                // Ignore restore errors on shutdown
            }

            app.StopAsync().GetAwaiter().GetResult();
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
