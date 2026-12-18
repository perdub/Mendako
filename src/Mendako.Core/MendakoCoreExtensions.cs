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
            ILoggingBuilder? loggingBuilder = null,
            MendakoHostOptions? hostOptions = null)
        {
            ArgumentNullException.ThrowIfNull(services);

            var resolvedOptions = hostOptions ?? new MendakoHostOptions();
            services.AddSingleton(resolvedOptions);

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
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                });
            });

            services.AddSingleton<IpLookupService>();
            services.AddSingleton<ScriptCompiler>();
            services.AddSingleton<ScriptLanguageService>();
            services.AddSingleton<ScriptManager<DnsScript>>();
            services.AddSingleton<GraphManager<DnsScript>>();

            services.AddScoped<SettingsRepository>();
            services.AddScoped<CertificateRepository>();
            services.AddSingleton<AuthoritativeDnsStore>();
            services.AddScoped<DnsZoneRepository>();
            services.AddHostedServiceAsSingletone<DomainListStore>();
            services.AddScoped<DomainListRepository>();
            services.AddHostedServiceAsSingletone<DnsClientStore>();
            services.AddScoped<DnsClientRepository>();
            services.AddScoped<IngressRepository>();

            if (!resolvedOptions.DisableHttps && !resolvedOptions.IsDesktop)
            {
                services.AddHostedServiceAsSingletone<ProxyEdgeHostedService>();
                services.AddHostedServiceAsSingletone<CertificateService>();
                services.AddSingleton<AcmeService>();
                services.AddSingleton<IAcmeRenewalProcessor>(sp => sp.GetRequiredService<AcmeService>());
            }
            else
            {
                // Keep injectable singletons registered for controllers without starting Edge/ACME background loops
                services.AddSingleton<ProxyEdgeHostedService>();
                services.AddSingleton<CertificateService>();
                services.AddSingleton<AcmeService>();
                services.AddSingleton<IAcmeRenewalProcessor>(sp => sp.GetRequiredService<AcmeService>());
            }

            services.AddDbContext<AppContext>();

            services.AddSingleton<AuthService>();
            services.AddSingleton<CertificateSecretProvider>();
            services.AddHostedServiceAsSingletone<NetworkInterfaceMonitorService>();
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
            var hostOptions = services.GetService<MendakoHostOptions>();

            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
            }

            await services.GetRequiredService<AuthoritativeDnsStore>().ReloadAsync(cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<RuntimeMetricsState>().InitializeAsync(services, cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<DomainListStore>().ReloadFromDbAsync(fetchExternalUrls: fetchExternalDomainLists, cancellationToken: cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<DnsClientStore>().ReloadFromDbAsync(cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<ScriptCompiler>().LoadAllFromDbAsync(services, cancellationToken).ConfigureAwait(false);
            services.GetRequiredService<ScriptManager<DnsScript>>().FindAllPlugins();

            if (hostOptions?.DisableAuth != true)
            {
                await services.GetRequiredService<AuthService>().InitializeAsync(cancellationToken).ConfigureAwait(false);
            }

            if (hostOptions?.DisableHttps != true)
            {
                await services.GetRequiredService<CertificateService>().LoadOrCreateCertificateAsync(cancellationToken).ConfigureAwait(false);
            }

            await services.GetRequiredService<GraphManager<DnsScript>>().LoadFromDb(cancellationToken).ConfigureAwait(false);
        }
    }
}
