using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mendako.Repositories;
using Microsoft.AspNetCore.WebUtilities;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace Mendako.Services
{
    public sealed class AuthService(IServiceProvider serviceProvider)
    {
        public const string SessionCookieName = "mendako_session";
        public const string PasswordHashSettingKey = "admin_password_hash";
        public const string SessionSecretSettingKey = "admin_session_secret";
        public const int MinimumPasswordLength = 6;

        private const int SaltBytes = 16;
        private const int HashBytes = 32;
        private const int MemoryKb = 19456;
        private const int Iterations = 2;
        private const int Parallelism = 1;
        private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(14);

        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private AuthState _state = AuthState.Empty;

        public bool IsConfigured => Volatile.Read(ref _state).IsConfigured;

        public async Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();

            var passwordHash = await settings.Read(PasswordHashSettingKey).ConfigureAwait(false);
            var sessionSecret = await settings.Read(SessionSecretSettingKey).ConfigureAwait(false);
            UpdateState(passwordHash, sessionSecret);
        }

        public bool ValidateSessionToken(string? token)
        {
            var state = Volatile.Read(ref _state);
            if (!state.IsConfigured || state.SigningKey is null || string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            var parts = token.Split('.');
            if (parts.Length != 3)
            {
                return false;
            }

            if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var expiresUnix))
            {
                return false;
            }

            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= expiresUnix)
            {
                return false;
            }

            byte[] providedSig;
            try
            {
                providedSig = WebEncoders.Base64UrlDecode(parts[2]);
            }
            catch (FormatException)
            {
                return false;
            }

            var payload = $"{parts[0]}.{parts[1]}";
            var expectedSig = HMACSHA256.HashData(state.SigningKey, Encoding.UTF8.GetBytes(payload));
            return providedSig.Length == expectedSig.Length
                && CryptographicOperations.FixedTimeEquals(providedSig, expectedSig);
        }

        public async Task<string> SetupPasswordAsync(string password, CancellationToken cancellationToken = default)
        {
            ValidatePasswordStrength(password);

            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await InitializeAsync(cancellationToken).ConfigureAwait(false);
                if (IsConfigured)
                {
                    throw new InvalidOperationException("Administrator password is already configured.");
                }

                var hash = await Task.Run(() => HashPassword(password), cancellationToken).ConfigureAwait(false);
                var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

                await PersistCredentialsAsync(hash, secret).ConfigureAwait(false);
                return CreateSessionToken(Volatile.Read(ref _state).SigningKey!);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task<string?> LoginAsync(string password, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(password))
            {
                return null;
            }

            if (!Volatile.Read(ref _state).Initialized)
            {
                await InitializeAsync(cancellationToken).ConfigureAwait(false);
            }

            var state = Volatile.Read(ref _state);
            if (!state.IsConfigured || string.IsNullOrWhiteSpace(state.PasswordHash) || state.SigningKey is null)
            {
                return null;
            }

            var valid = await Task.Run(() => VerifyPassword(password, state.PasswordHash), cancellationToken)
                .ConfigureAwait(false);

            return valid ? CreateSessionToken(state.SigningKey) : null;
        }

        public async Task<string> ChangePasswordAsync(
            string currentPassword,
            string newPassword,
            CancellationToken cancellationToken = default)
        {
            ValidatePasswordStrength(newPassword);

            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await InitializeAsync(cancellationToken).ConfigureAwait(false);
                var state = Volatile.Read(ref _state);
                if (!state.IsConfigured || string.IsNullOrWhiteSpace(state.PasswordHash))
                {
                    throw new InvalidOperationException("Administrator password is not configured.");
                }

                var currentValid = await Task.Run(
                    () => VerifyPassword(currentPassword, state.PasswordHash),
                    cancellationToken).ConfigureAwait(false);

                if (!currentValid)
                {
                    throw new UnauthorizedAccessException("Current password is incorrect.");
                }

                var nextHash = await Task.Run(() => HashPassword(newPassword), cancellationToken).ConfigureAwait(false);
                var nextSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

                await PersistCredentialsAsync(nextHash, nextSecret).ConfigureAwait(false);
                return CreateSessionToken(Volatile.Read(ref _state).SigningKey!);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public static string HashPassword(string password)
        {
            var salt = RandomNumberGenerator.GetBytes(SaltBytes);
            var hash = ComputeArgon2id(password, salt, MemoryKb, Iterations, Parallelism, HashBytes);
            return FormattableString.Invariant(
                $"$argon2id$v=19$m={MemoryKb},t={Iterations},p={Parallelism}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
        }

        public static bool VerifyPassword(string password, string encodedHash)
        {
            if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(encodedHash))
            {
                return false;
            }

            var segments = encodedHash.Split('$', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length != 5
                || !string.Equals(segments[0], "argon2id", StringComparison.Ordinal)
                || !string.Equals(segments[1], "v=19", StringComparison.Ordinal))
            {
                return false;
            }

            if (!TryParseCostParams(segments[2], out var memoryKb, out var iterations, out var parallelism))
            {
                return false;
            }

            byte[] salt;
            byte[] expected;
            try
            {
                salt = Convert.FromBase64String(segments[3]);
                expected = Convert.FromBase64String(segments[4]);
            }
            catch (FormatException)
            {
                return false;
            }

            if (expected.Length == 0)
            {
                return false;
            }

            var actual = ComputeArgon2id(password, salt, memoryKb, iterations, parallelism, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }

        private static byte[] ComputeArgon2id(
            string password,
            byte[] salt,
            int memoryKb,
            int iterations,
            int parallelism,
            int outputLength)
        {
            var parameters = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
                .WithVersion(Argon2Parameters.Version13)
                .WithSalt(salt)
                .WithMemoryAsKB(memoryKb)
                .WithIterations(iterations)
                .WithParallelism(parallelism)
                .Build();

            var generator = new Argon2BytesGenerator();
            generator.Init(parameters);

            var result = new byte[outputLength];
            generator.GenerateBytes(Encoding.UTF8.GetBytes(password), result);
            return result;
        }

        private static bool TryParseCostParams(
            string segment,
            out int memoryKb,
            out int iterations,
            out int parallelism)
        {
            memoryKb = 0;
            iterations = 0;
            parallelism = 0;

            foreach (var item in segment.Split(','))
            {
                var kv = item.Split('=');
                if (kv.Length != 2 || !int.TryParse(kv[1], CultureInfo.InvariantCulture, out var parsed))
                {
                    return false;
                }

                switch (kv[0])
                {
                    case "m":
                        memoryKb = parsed;
                        break;
                    case "t":
                        iterations = parsed;
                        break;
                    case "p":
                        parallelism = parsed;
                        break;
                }
            }

            return memoryKb > 0 && iterations > 0 && parallelism > 0;
        }

        private static void ValidatePasswordStrength(string password)
        {
            if (string.IsNullOrWhiteSpace(password) || password.Length < MinimumPasswordLength)
            {
                throw new ArgumentException($"Password must be at least {MinimumPasswordLength} characters long.", nameof(password));
            }
        }

        private static string CreateSessionToken(byte[] signingKey)
        {
            var expiresUnix = DateTimeOffset.UtcNow.Add(SessionLifetime).ToUnixTimeSeconds();
            var nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
            var payload = $"{expiresUnix.ToString(CultureInfo.InvariantCulture)}.{nonce}";
            var signature = HMACSHA256.HashData(signingKey, Encoding.UTF8.GetBytes(payload));
            return $"{payload}.{WebEncoders.Base64UrlEncode(signature)}";
        }

        private async Task PersistCredentialsAsync(string passwordHash, string sessionSecret)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
            await settings.Write(PasswordHashSettingKey, passwordHash).ConfigureAwait(false);
            await settings.Write(SessionSecretSettingKey, sessionSecret).ConfigureAwait(false);
            UpdateState(passwordHash, sessionSecret);
        }

        private void UpdateState(string? passwordHash, string? sessionSecret)
        {
            if (string.IsNullOrWhiteSpace(passwordHash) || string.IsNullOrWhiteSpace(sessionSecret))
            {
                Interlocked.Exchange(ref _state, new AuthState(Initialized: true, PasswordHash: null, SigningKey: null));
                return;
            }

            var signingKey = SHA256.HashData(Encoding.UTF8.GetBytes($"{sessionSecret}:{passwordHash}"));
            Interlocked.Exchange(ref _state, new AuthState(Initialized: true, PasswordHash: passwordHash, SigningKey: signingKey));
        }

        private sealed record AuthState(bool Initialized, string? PasswordHash, byte[]? SigningKey)
        {
            public bool IsConfigured => !string.IsNullOrWhiteSpace(PasswordHash) && SigningKey is not null;
            public static AuthState Empty { get; } = new(false, null, null);
        }
    }
}
