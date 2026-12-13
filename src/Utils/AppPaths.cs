namespace Mendako.Utils
{
    public static class AppPaths
    {
        public static string DataDirectory => OperatingSystem.IsLinux()
            ? "/data"
            : Path.Combine(Directory.GetCurrentDirectory(), "data");

        public static string DatabasePath => Path.Combine(DataDirectory, "app.db");

        public static string AssembliesDirectory => Path.Combine(DataDirectory, "assemblies");

        public static string CertificateSecretPath => Path.Combine(DataDirectory, ".cert-secret");
    }
}
