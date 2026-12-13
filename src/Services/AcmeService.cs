using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using Mendako.DTOs;
using Mendako.Repositories;
using Mendako.Utils;

namespace Mendako.Services
{
    public sealed class AcmeService(
        IServiceProvider serviceProvider,
        NetworkInterfaceMonitorService networkMonitor,
        ILogger<AcmeService> logger)
    {
        public const string AcmeSettingsKey = "acme_settings";
        public const string AcmeCertificateSettingKey = "acme_tls_pfx";
        public const string AcmeLastAttemptKey = "acme_last_attempt_utc";
        public const string AcmeLastErrorKey = "acme_last_error";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private static readonly TimeSpan AutoRetryCooldown = TimeSpan.FromHours(1);
        private static readonly TimeSpan RenewalRemainingThreshold = TimeSpan.FromHours(60);

        private readonly ConcurrentDictionary<string, string> _httpChallenges = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _issueLock = new(1, 1);

        public bool TryGetHttpChallenge(string token, out string keyAuthorization)
        {
            return _httpChallenges.TryGetValue(token, out keyAuthorization!);
        }

        public void SetHttpChallenge(string token, string keyAuthorization)
        {
            _httpChallenges[token] = keyAuthorization;
        }

        public void RemoveHttpChallenge(string token)
        {
            _httpChallenges.TryRemove(token, out _);
        }

        public IReadOnlyList<string> GetDetectedPublicIps()
        {
            return NetworkAddressClassifier.GetPublicIpAddresses(networkMonitor);
        }

        public async Task<AcmeSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
            var raw = await settings.Read(AcmeSettingsKey).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<AcmeSettingsDto>(raw, JsonOptions);
                    if (parsed is not null)
                    {
                        return NormalizeSettings(parsed);
                    }
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "Invalid JSON in '{Key}', using defaults.", AcmeSettingsKey);
                }
            }

            return DefaultSettings();
        }

        public async Task<AcmeSettingsDto> SaveSettingsAsync(
            UpdateAcmeSettingsRequest request,
            CancellationToken cancellationToken = default)
        {
            var normalized = NormalizeSettings(new AcmeSettingsDto(
                request.Enabled,
                request.Environment,
                request.ChallengeType,
                request.Email,
                request.TargetMode,
                request.ManualIdentifiers ?? []));

            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
            await settings.Write(AcmeSettingsKey, JsonSerializer.Serialize(normalized, JsonOptions)).ConfigureAwait(false);
            return normalized;
        }

        public async Task<(DateTime? LastAttemptUtc, string? LastError)> GetLastAttemptStatusAsync()
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();

            var attemptRaw = await settings.Read(AcmeLastAttemptKey).ConfigureAwait(false);
            var errorRaw = await settings.Read(AcmeLastErrorKey).ConfigureAwait(false);

            DateTime? attemptUtc = DateTime.TryParse(
                attemptRaw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed)
                ? parsed
                : null;

            return (attemptUtc, string.IsNullOrWhiteSpace(errorRaw) ? null : errorRaw);
        }

        public async Task<X509Certificate2?> TryLoadValidAcmeCertificateAsync()
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
            var pfxBase64 = await settings.Read(AcmeCertificateSettingKey).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(pfxBase64))
            {
                return null;
            }

            try
            {
                var pfxBytes = Convert.FromBase64String(pfxBase64);
                var cert = X509CertificateLoader.LoadPkcs12(pfxBytes, ReadOnlySpan<char>.Empty);
                if (cert.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
                {
                    cert.Dispose();
                    return null;
                }

                return cert;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load saved ACME certificate from settings.");
                return null;
            }
        }

        public async Task ClearAcmeCertificateAsync()
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
            await settings.Write(AcmeCertificateSettingKey, string.Empty).ConfigureAwait(false);
        }

        public bool NeedsRenewal(X509Certificate2? currentCert, bool isAcmeCertificate)
        {
            if (!isAcmeCertificate || currentCert is null)
            {
                return true;
            }

            var remaining = currentCert.NotAfter.ToUniversalTime() - DateTime.UtcNow;
            return remaining <= RenewalRemainingThreshold;
        }

        public async Task TryAutoIssueOrRenewAsync(CertificateService certificateService, CancellationToken cancellationToken)
        {
            var config = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            if (!config.Enabled || !NeedsRenewal(certificateService.CurrentCertificate, certificateService.IsAcmeCertificate))
            {
                return;
            }

            var (lastAttempt, lastError) = await GetLastAttemptStatusAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(lastError)
                && lastAttempt.HasValue
                && DateTime.UtcNow - lastAttempt.Value < AutoRetryCooldown)
            {
                return;
            }

            var targets = ResolveTargets(config);
            if (targets.Count == 0)
            {
                return;
            }

            try
            {
                await IssueCertificateAsync(certificateService, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Automatic ACME certificate issuance failed; keeping current certificate.");
            }
        }

        public async Task<X509Certificate2> IssueCertificateAsync(
            CertificateService certificateService,
            CancellationToken cancellationToken = default)
        {
            await _issueLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var config = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
                var targets = ResolveTargets(config);
                if (targets.Count == 0)
                {
                    throw new InvalidOperationException("No public IP addresses or identifiers configured for ACME.");
                }

                if (!string.Equals(config.ChallengeType, "http-01", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Challenge '{config.ChallengeType}' is not supported yet.");
                }

                await RecordAttemptAsync(null).ConfigureAwait(false);

                var acme = await CreateAcmeContextAsync(config).ConfigureAwait(false);
                var order = await CreateOrderAsync(acme, targets).ConfigureAwait(false);
                await FulfillHttpAuthorizationsAsync(order, cancellationToken).ConfigureAwait(false);

                var certKey = KeyFactory.NewKey(KeyAlgorithm.ES256);
                var certChain = await order.Generate(new CsrInfo(), certKey).ConfigureAwait(false);
                var pfxBytes = certChain.ToPfx(certKey).Build("mendako", string.Empty);

                await SaveIssuedCertificateAsync(pfxBytes).ConfigureAwait(false);
                var loaded = X509CertificateLoader.LoadPkcs12(pfxBytes, ReadOnlySpan<char>.Empty);
                certificateService.SetAcmeCertificate(loaded);

                logger.LogInformation(
                    "Issued ACME ({Environment}) certificate for [{Targets}], valid until {ExpiresUtc:O}.",
                    config.Environment,
                    string.Join(", ", targets),
                    loaded.NotAfter.ToUniversalTime());

                return loaded;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await RecordAttemptAsync(ex.Message).ConfigureAwait(false);
                throw;
            }
            finally
            {
                _issueLock.Release();
            }
        }

        private IReadOnlyList<string> ResolveTargets(AcmeSettingsDto config)
        {
            if (string.Equals(config.TargetMode, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return config.ManualIdentifiers
                    .Select(x => x.Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            return GetDetectedPublicIps();
        }

        private async Task<AcmeContext> CreateAcmeContextAsync(AcmeSettingsDto config)
        {
            var isStaging = string.Equals(config.Environment, "staging", StringComparison.OrdinalIgnoreCase);
            var directoryUri = isStaging ? WellKnownServers.LetsEncryptStagingV2 : WellKnownServers.LetsEncryptV2;
            var accountKeySetting = isStaging ? "acme_account_pem_staging" : "acme_account_pem_production";

            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
            var existingPem = await settings.Read(accountKeySetting).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(existingPem))
            {
                try
                {
                    var existingKey = KeyFactory.FromPem(existingPem);
                    var existingAcme = new AcmeContext(directoryUri, existingKey);
                    await existingAcme.Account().ConfigureAwait(false);
                    return existingAcme;
                }
                catch (AcmeRequestException ex)
                {
                    logger.LogWarning(ex, "Saved ACME account could not be loaded; creating a new account.");
                }
            }

            var acme = new AcmeContext(directoryUri);
            var contacts = string.IsNullOrWhiteSpace(config.Email)
                ? Array.Empty<string>()
                : [$"mailto:{config.Email.Trim()}"];

            await acme.NewAccount(contacts, termsOfServiceAgreed: true).ConfigureAwait(false);
            await settings.Write(accountKeySetting, acme.AccountKey.ToPem()).ConfigureAwait(false);
            return acme;
        }

        private static async Task<IOrderContext> CreateOrderAsync(AcmeContext acme, IReadOnlyList<string> targets)
        {
            var hasIp = targets.Any(t => IPAddress.TryParse(t, out _));
            if (hasIp)
            {
                return await acme.NewOrderWithProfile(targets.ToArray(), "shortlived").ConfigureAwait(false);
            }

            return await acme.NewOrder(targets.ToArray()).ConfigureAwait(false);
        }

        private async Task FulfillHttpAuthorizationsAsync(IOrderContext order, CancellationToken cancellationToken)
        {
            var authzs = await order.Authorizations().ConfigureAwait(false);
            foreach (var authz in authzs)
            {
                var authzResource = await authz.Resource().ConfigureAwait(false);
                if (authzResource.Status == AuthorizationStatus.Valid)
                {
                    continue;
                }

                var challenge = await authz.Http().ConfigureAwait(false)
                    ?? throw new InvalidOperationException("ACME server did not offer an HTTP-01 challenge.");

                SetHttpChallenge(challenge.Token, challenge.KeyAuthz);
                try
                {
                    await challenge.Validate().ConfigureAwait(false);
                    await WaitForChallengeAsync(challenge, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    RemoveHttpChallenge(challenge.Token);
                }
            }
        }

        private static async Task WaitForChallengeAsync(IChallengeContext challenge, CancellationToken cancellationToken)
        {
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var state = await challenge.Resource().ConfigureAwait(false);
                if (state.Status == ChallengeStatus.Valid)
                {
                    return;
                }

                if (state.Status == ChallengeStatus.Invalid)
                {
                    throw new InvalidOperationException(state.Error?.Detail ?? "ACME HTTP-01 challenge validation failed.");
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }

            throw new TimeoutException("Timed out waiting for ACME HTTP-01 challenge validation.");
        }

        private async Task SaveIssuedCertificateAsync(byte[] pfxBytes)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
            await settings.Write(AcmeCertificateSettingKey, Convert.ToBase64String(pfxBytes)).ConfigureAwait(false);
            await settings.Write(AcmeLastErrorKey, string.Empty).ConfigureAwait(false);
            await settings.Write(AcmeLastAttemptKey, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }

        private async Task RecordAttemptAsync(string? error)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
            await settings.Write(AcmeLastAttemptKey, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)).ConfigureAwait(false);
            await settings.Write(AcmeLastErrorKey, error ?? string.Empty).ConfigureAwait(false);
        }

        private static AcmeSettingsDto DefaultSettings() => new(
            Enabled: true,
            Environment: "production",
            ChallengeType: "http-01",
            Email: null,
            TargetMode: "auto",
            ManualIdentifiers: []);

        private static AcmeSettingsDto NormalizeSettings(AcmeSettingsDto raw)
        {
            var env = string.Equals(raw.Environment, "staging", StringComparison.OrdinalIgnoreCase)
                ? "staging"
                : "production";
            var challenge = string.Equals(raw.ChallengeType, "dns-01", StringComparison.OrdinalIgnoreCase)
                ? "dns-01"
                : "http-01";
            var targetMode = string.Equals(raw.TargetMode, "manual", StringComparison.OrdinalIgnoreCase)
                ? "manual"
                : "auto";
            var manual = (raw.ManualIdentifiers ?? [])
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var email = string.IsNullOrWhiteSpace(raw.Email) ? null : raw.Email.Trim();

            return new AcmeSettingsDto(raw.Enabled, env, challenge, email, targetMode, manual);
        }
    }
}
