using Mendako.Repositories;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Mendako.Services.Ingress;
using Mendako.Utils;
using Microsoft.EntityFrameworkCore;

namespace Mendako
{
    public static class MendakoCoreExtensions
    {
        public static IServiceCollection AddMendakoCore(
            this IServiceCollection services,
            ILoggingBuilder? loggingBuilder = null)
        {
            ArgumentNullException.ThrowIfNull(services);

            var inMemoryLogStore = new InMemoryLogStore();
            services.AddSingleton(inMemoryLogStore);
            services.AddSingleton<DnsQueryLogStore>();
            loggingBuilder?.AddProvider(new InMemoryLoggerProvider(inMemoryLogStore));

            services.AddSingleton<AppRuntimeInfo>();
            services.AddMemoryCache();
            services.AddHttpClient();
            services.ConfigureHttpClientDefaults(http =>
            {
                http.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AutomaticDecompression = System.Net.DecompressionMethods.All,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                    ConnectTimeout = TimeSpan.FromSeconds(10),
                });
            });
            services.AddHttpClient(nameof(DomainListStore), client =>
            {
                client.Timeout = TimeSpan.FromSeconds(25);
            });
            services.AddHttpClient(nameof(IpListStore), client =>
            {
                client.Timeout = TimeSpan.FromSeconds(25);
            });

            services.AddSingleton<IpLookupService>();
            services.AddSingleton<ScriptCompiler>();
            services.AddSingleton<ScriptLanguageService>();
            services.AddSingleton<ScriptManager<DnsScript>>();
            services.AddSingleton<ScriptManager<ScheduledScript>>();
            services.AddSingleton<GraphManager<DnsScript>>();
            services.AddHostedServiceAsSingletone<JobSchedulerHostedService>();

            services.AddScoped<SettingsRepository>();
            services.AddScoped<CertificateRepository>();
            services.AddSingleton<AuthoritativeDnsStore>();
            services.AddScoped<DnsZoneRepository>();
            services.AddHostedServiceAsSingletone<DomainListStore>();
            services.AddSingleton<IListManager>(sp => sp.GetRequiredService<DomainListStore>());
            services.AddHostedServiceAsSingletone<IpListStore>();
            services.AddSingleton<IIpListManager>(sp => sp.GetRequiredService<IpListStore>());
            services.AddHostedServiceAsSingletone<GeoIpDatabaseStore>();
            services.AddHostedServiceAsSingletone<SpamhausDropStore>();
            services.AddSingleton<IIpIntelService, IpIntelService>();
            services.AddScoped<DomainListRepository>();
            services.AddScoped<IpListRepository>();
            services.AddHostedServiceAsSingletone<DnsClientStore>();
            services.AddScoped<DnsClientRepository>();
            services.AddScoped<IngressRepository>();
            services.AddHostedServiceAsSingletone<ProxyEdgeHostedService>();

            services.AddDbContext<AppContext>();

            services.AddSingleton<AuthService>();
            services.AddSingleton<CertificateSecretProvider>();
            services.AddHostedServiceAsSingletone<CertificateService>();
            services.AddHostedServiceAsSingletone<NetworkInterfaceMonitorService>();
            services.AddSingleton<AcmeService>();
            services.AddSingleton<IAcmeRenewalProcessor>(sp => sp.GetRequiredService<AcmeService>());
            services.AddSingleton<RuntimeMetricsState>();
            services.AddHostedServiceAsSingletone<DnsListenService>();
            services.AddHostedServiceAsSingletone<SystemMetricsService>();

            return services;
        }

        public static async Task InitializeMendakoCoreAsync(
            this IServiceProvider services,
            bool fetchExternalDomainLists = false,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.GetRequiredService<AppRuntimeInfo>();

            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
                await GraphManager<DnsScript>.BackfillCompressedSnapshotsAsync(db, cancellationToken).ConfigureAwait(false);

                var bufSettings = await db.Settings
                    .AsNoTracking()
                    .Where(s => s.Key == DnsQueryLogStore.CapacitySettingKey || s.Key == InMemoryLogStore.CapacitySettingKey)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                foreach (var s in bufSettings)
                {
                    if (int.TryParse(s.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var cap))
                    {
                        if (string.Equals(s.Key, DnsQueryLogStore.CapacitySettingKey, StringComparison.Ordinal))
                        {
                            services.GetService<DnsQueryLogStore>()?.Resize(cap);
                        }
                        else if (string.Equals(s.Key, InMemoryLogStore.CapacitySettingKey, StringComparison.Ordinal))
                        {
                            services.GetService<InMemoryLogStore>()?.Resize(cap);
                        }
                    }
                }
            }

            await services.GetRequiredService<AuthoritativeDnsStore>().ReloadAsync(cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<RuntimeMetricsState>().InitializeAsync(services, cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<DomainListStore>().ReloadFromDbAsync(fetchExternalUrls: fetchExternalDomainLists, cancellationToken: cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<IpListStore>().ReloadFromDbAsync(fetchExternalUrls: fetchExternalDomainLists, cancellationToken: cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<DnsClientStore>().ReloadFromDbAsync(cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<ScriptCompiler>().LoadAllFromDbAsync(services, cancellationToken).ConfigureAwait(false);
            services.GetRequiredService<ScriptManager<DnsScript>>().FindAllPlugins();
            services.GetRequiredService<ScriptManager<ScheduledScript>>().FindAllPlugins();
            await services.GetRequiredService<AuthService>().InitializeAsync(cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<CertificateService>().LoadOrCreateCertificateAsync(cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<GraphManager<DnsScript>>().LoadFromDb(cancellationToken).ConfigureAwait(false);
        }
    }
}
