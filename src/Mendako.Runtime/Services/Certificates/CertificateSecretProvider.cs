using System.Security.Cryptography;
using Mendako.Utils;

namespace Mendako.Services
{
    public sealed class CertificateSecretProvider(IConfiguration? configuration = null)
    {
        private readonly Lock _lock = new();
        private string? _cachedPassword;

        public string GetOrCreatePassword()
        {
            if (_cachedPassword is not null)
            {
                return _cachedPassword;
            }

            lock (_lock)
            {
                if (_cachedPassword is not null)
                {
                    return _cachedPassword;
                }

                var configured = configuration?["MENDAKO_PFX_PASSWORD"]
                    ?? configuration?["Certificates:PfxPassword"];
                if (!string.IsNullOrWhiteSpace(configured))
                {
                    _cachedPassword = configured;
                    return _cachedPassword;
                }

                var secretPath = configuration?["Certificates:SecretFilePath"]
                    ?? AppPaths.CertificateSecretPath;

                if (File.Exists(secretPath))
                {
                    var existing = File.ReadAllText(secretPath).Trim();
                    if (!string.IsNullOrEmpty(existing))
                    {
                        _cachedPassword = existing;
                        return _cachedPassword;
                    }
                }

                var dir = Path.GetDirectoryName(secretPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var generated = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                File.WriteAllText(secretPath, generated);

                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(secretPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                _cachedPassword = generated;
                return _cachedPassword;
            }
        }
    }
}
