namespace Mendako.Utils
{
    public static class AppPaths
    {
        public static string DataDirectory
        {
            get
            {
                var overrideDir = Environment.GetEnvironmentVariable("MENDAKO_DATA_DIR");
                if (!string.IsNullOrWhiteSpace(overrideDir))
                {
                    return overrideDir;
                }

                if (OperatingSystem.IsLinux())
                {
                    return "/data";
                }

                if (OperatingSystem.IsWindows())
                {
                    var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!string.IsNullOrWhiteSpace(localAppData))
                    {
                        return Path.Combine(localAppData, "Mendako");
                    }
                }

                return Path.Combine(Directory.GetCurrentDirectory(), "data");
            }
        }

        public static string DatabasePath => Path.Combine(DataDirectory, "app.db");

        public static string AssembliesDirectory => Path.Combine(DataDirectory, "assemblies");

        public static string CertificateSecretPath => Path.Combine(DataDirectory, ".cert-secret");
    }
}
