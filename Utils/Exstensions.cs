namespace Mendako.Utils
{
    public static class Exstensions
    {
        public static IServiceCollection AddHostedServiceAsSingletone<T>(this IServiceCollection services) where T : class, IHostedService
        {
            services.AddSingleton<T>();
            services.AddHostedService<T>(provider=> provider.GetRequiredService<T>());
            return services;
        }
    }
}
