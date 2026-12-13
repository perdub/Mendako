using System.Reflection;

namespace Mendako.Utils
{
    public sealed class AppRuntimeInfo(IConfiguration configuration)
    {
        public DateTime StartedAtUtc { get; } = DateTime.UtcNow;

        public (string Version, string? Commit) GetVersionInfo()
        {
            var infoAttr = Assembly.GetEntryAssembly()?
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;

            var version = configuration["APP_VERSION"];
            var commit = configuration["GIT_COMMIT"];

            if (!string.IsNullOrWhiteSpace(infoAttr))
            {
                var plusIdx = infoAttr.IndexOf('+', StringComparison.Ordinal);
                if (plusIdx >= 0)
                {
                    version ??= infoAttr[..plusIdx];
                    commit ??= infoAttr[(plusIdx + 1)..];
                }
                else
                {
                    version ??= infoAttr;
                }
            }

            version ??= Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0-dev";
            if (!string.IsNullOrWhiteSpace(commit) && commit.Length > 7)
            {
                commit = commit[..7];
            }

            return (version, string.IsNullOrWhiteSpace(commit) ? null : commit);
        }
    }
}
