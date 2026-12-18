using Mendako.Repositories;

namespace Mendako.Services
{
    public sealed class RuntimeMetricsState(IConfiguration? configuration = null)
    {
        public const string SettingKey = "metrics_enabled";
        public const string ConfigKey = "Metrics:Enabled";

        private volatile bool _enabled = ParseBool(configuration?[ConfigKey], fallback: true);

        public bool IsEnabled => _enabled;

        public void SetEnabled(bool enabled) => _enabled = enabled;

        public async Task InitializeAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
            var entry = await settings.ReadEntry(SettingKey, cancellationToken).ConfigureAwait(false);
            _enabled = ParseBool(entry?.Value ?? configuration?[ConfigKey], fallback: true);
        }

        public static bool ParseBool(string? raw, bool fallback = true)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return fallback;
            }

            if (bool.TryParse(raw.Trim(), out var parsed))
            {
                return parsed;
            }

            return raw.Trim() switch
            {
                "1" => true,
                "0" => false,
                _ => fallback,
            };
        }
    }
}
