using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using Mendako.DTOs;
using Mendako.Models;
using Mendako.Repositories;
using Mendako.Utils;

namespace Mendako.Services
{
    public sealed class AcmeService(
        IServiceProvider serviceProvider,
        NetworkInterfaceMonitorService networkMonitor,
        ILogger<AcmeService> logger) : IAcmeRenewalProcessor
    {
        public const string AcmeSettingsKey = "acme_settings";
        public const string AcmeLastAttemptKey = "acme_last_attempt_utc";
        public const string AcmeLastErrorKey = "acme_last_error";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private static readonly TimeSpan AutoRetryCooldown = TimeSpan.FromMinutes(15);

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
            await settings.Write(AcmeLastErrorKey, string.Empty).ConfigureAwait(false);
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

        public async Task ProcessStartupAndRenewalsAsync(
            CertificateService certificateService,
            CancellationToken cancellationToken)
        {
            await RenewDueCertificatesAsync(certificateService, cancellationToken).ConfigureAwait(false);

            var config = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            if (!config.Enabled || !string.Equals(config.ChallengeType, "http-01", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var targets = ResolveAutoOrConfiguredTargets(config);
            if (targets.Count == 0)
            {
                return;
            }

            if (await HasValidCertForTargetsAsync(targets, cancellationToken).ConfigureAwait(false))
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

            try
            {
                var setAsAdmin = !certificateService.IsAcmeCertificate;
                await IssueCertificateAsync(
                    certificateService,
                    new IssueCertificateRequest(
                        Domain: string.Join(", ", targets),
                        Environment: config.Environment,
                        ChallengeType: config.ChallengeType,
                        Email: config.Email,
                        AutoRenew: true,
                        SetAsAdmin: setAsAdmin),
                    renewCertificateId: null,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Automatic ACME certificate issuance failed for [{Targets}].", string.Join(", ", targets));

                // If combined dual-stack / multi-IP order failed (e.g. one family blocked on port 80),
                // try issuing each public IP individually (IPv4 first) so reachable IPs still get a cert.
                if (targets.Count > 1 && string.Equals(config.TargetMode, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    var orderedTargets = targets
                        .OrderBy(t => t.Contains(':', StringComparison.Ordinal) ? 1 : 0)
                        .ToList();

                    foreach (var singleTarget in orderedTargets)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }

                        if (await HasValidCertForTargetsAsync([singleTarget], cancellationToken).ConfigureAwait(false))
                        {
                            continue;
                        }

                        try
                        {
                            var setAsAdmin = !certificateService.IsAcmeCertificate;
                            await IssueCertificateAsync(
                                certificateService,
                                new IssueCertificateRequest(
                                    Domain: singleTarget,
                                    Environment: config.Environment,
                                    ChallengeType: config.ChallengeType,
                                    Email: config.Email,
                                    AutoRenew: true,
                                    SetAsAdmin: setAsAdmin),
                                renewCertificateId: null,
                                cancellationToken: cancellationToken,
                                expandDefaultSans: false).ConfigureAwait(false);
                        }
                        catch (Exception singleEx) when (singleEx is not OperationCanceledException)
                        {
                            logger.LogWarning(singleEx, "Automatic per-IP ACME fallback failed for '{Target}'.", singleTarget);
                        }
                    }
                }
            }
        }

        public async Task<TlsCertificate> IssueCertificateAsync(
            CertificateService certificateService,
            IssueCertificateRequest request,
            Guid? renewCertificateId = null,
            CancellationToken cancellationToken = default,
            bool expandDefaultSans = true)
        {
            await _issueLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var config = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
                var targets = ParseTargets(request.Domain);
                if (targets.Count == 0)
                {
                    targets = ResolveAutoOrConfiguredTargets(config);
                }

                if (targets.Count == 0)
                {
                    throw new InvalidOperationException("No domain, IP address, or detected public IP provided for ACME.");
                }

                var challengeType = string.IsNullOrWhiteSpace(request.ChallengeType)
                    ? config.ChallengeType
                    : request.ChallengeType.Trim().ToLowerInvariant();
                if (!string.Equals(challengeType, "http-01", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(challengeType, "dns-01", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Challenge '{challengeType}' is not supported.");
                }

                if (expandDefaultSans && !renewCertificateId.HasValue)
                {
                    targets = ExpandDefaultSans(targets, challengeType, config);
                }

                var environment = string.Equals(request.Environment, "staging", StringComparison.OrdinalIgnoreCase)
                    ? "staging"
                    : "production";
                var email = string.IsNullOrWhiteSpace(request.Email) ? config.Email : request.Email.Trim();

                await RecordAttemptAsync(null).ConfigureAwait(false);

                var acme = await CreateAcmeContextAsync(environment, email).ConfigureAwait(false);
                IOrderContext order;
                try
                {
                    order = await CreateOrderAsync(acme, targets).ConfigureAwait(false);
                }
                catch (AcmeRequestException ex) when (IsAccountMissingError(ex))
                {
                    logger.LogWarning(ex, "Saved ACME account for '{Environment}' was rejected as missing; recreating account and retrying order.", environment);
                    acme = await CreateAcmeContextAsync(environment, email, forceNewAccount: true).ConfigureAwait(false);
                    order = await CreateOrderAsync(acme, targets).ConfigureAwait(false);
                }

                if (string.Equals(challengeType, "dns-01", StringComparison.OrdinalIgnoreCase))
                {
                    await FulfillDnsAuthorizationsAsync(order, acme, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await FulfillHttpAuthorizationsAsync(order, cancellationToken).ConfigureAwait(false);
                }

                var certKey = KeyFactory.NewKey(KeyAlgorithm.ES256);
                var certChain = await FinalizeAndDownloadAsync(order, certKey, cancellationToken).ConfigureAwait(false);
                var pfxPassword = certificateService.GetPfxPassword();
                var pfxBytes = certChain.ToPfx(certKey).Build("mendako", pfxPassword);
                var pfxBase64 = Convert.ToBase64String(pfxBytes);

                using var parsed = CertificateService.LoadX509(pfxBase64, "pfx", pfxPassword);
                var entity = await SaveCertificateRecordAsync(
                    targets,
                    pfxBase64,
                    parsed,
                    challengeType,
                    environment,
                    request.AutoRenew,
                    request.SetAsAdmin,
                    renewCertificateId,
                    cancellationToken).ConfigureAwait(false);

                await RecordAttemptAsync(null).ConfigureAwait(false);
                await certificateService.ReloadSnapshotAsync(ensureFallback: true, cancellationToken).ConfigureAwait(false);

                logger.LogInformation(
                    "Issued ACME ({Environment}) certificate for [{Targets}], valid until {ExpiresUtc:O}.",
                    environment,
                    entity.Domain,
                    entity.ExpiresAtUtc);

                return entity;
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

        private async Task RenewDueCertificatesAsync(
            CertificateService certificateService,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<TlsCertificate> dueCerts;
            await using (var scope = serviceProvider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var certRepo = scope.ServiceProvider.GetService<CertificateRepository>() ?? new CertificateRepository(db);
                var all = await certRepo.GetAllAsync(cancellationToken).ConfigureAwait(false);
                dueCerts = all.Where(IsRenewalDue).ToList();
            }

            if (dueCerts.Count == 0)
            {
                return;
            }

            var config = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var cert in dueCerts)
            {
                try
                {
                    await IssueCertificateAsync(
                        certificateService,
                        new IssueCertificateRequest(
                            Domain: cert.Domain,
                            Environment: cert.Environment,
                            ChallengeType: cert.ChallengeType,
                            Email: config.Email,
                            AutoRenew: cert.AutoRenew,
                            SetAsAdmin: false),
                        renewCertificateId: cert.Id,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Failed to auto-renew certificate '{Id}' ({Domain}).", cert.Id, cert.Domain);
                }
            }
        }

        private async Task<bool> HasValidCertForTargetsAsync(
            IReadOnlyList<string> targets,
            CancellationToken cancellationToken)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppContext>();
            var certRepo = scope.ServiceProvider.GetService<CertificateRepository>() ?? new CertificateRepository(db);
            var existing = await certRepo.GetAllAsync(cancellationToken).ConfigureAwait(false);
            var now = DateTime.UtcNow;

            return existing.Any(c =>
                c.ExpiresAtUtc > now
                && (string.Equals(c.ChallengeType, "http-01", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.ChallengeType, "dns-01", StringComparison.OrdinalIgnoreCase))
                && targets.All(t => DomainListContainsTarget(c.Domain, t)));
        }

        private static bool DomainListContainsTarget(string domainField, string target)
        {
            var isTargetIp = IPAddress.TryParse(target.Trim(), out var targetIp);
            if (isTargetIp && targetIp is not null && targetIp.IsIPv4MappedToIPv6)
            {
                targetIp = targetIp.MapToIPv4();
            }

            foreach (var token in domainField.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (isTargetIp)
                {
                    if (IPAddress.TryParse(token, out var tokenIp))
                    {
                        if (tokenIp.IsIPv4MappedToIPv6)
                        {
                            tokenIp = tokenIp.MapToIPv4();
                        }

                        if (tokenIp.Equals(targetIp))
                        {
                            return true;
                        }
                    }
                }
                else if (string.Equals(token.TrimEnd('.'), target.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsRenewalDue(TlsCertificate cert)
        {
            if (!cert.AutoRenew || (!string.Equals(cert.ChallengeType, "http-01", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(cert.ChallengeType, "dns-01", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            var totalLifetime = cert.ExpiresAtUtc - cert.IssuedAtUtc;
            var threshold = totalLifetime <= TimeSpan.FromDays(10)
                ? TimeSpan.FromHours(60)
                : TimeSpan.FromDays(30);

            return cert.ExpiresAtUtc - DateTime.UtcNow <= threshold;
        }

        private IReadOnlyList<string> ResolveAutoOrConfiguredTargets(AcmeSettingsDto config)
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

        private static IReadOnlyList<string> ParseTargets(string? domainField)
        {
            if (string.IsNullOrWhiteSpace(domainField))
            {
                return [];
            }

            return domainField
                .Split([',', ';', '\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private async Task<TlsCertificate> SaveCertificateRecordAsync(
            IReadOnlyList<string> targets,
            string pem,
            X509Certificate2 parsed,
            string challengeType,
            string environment,
            bool autoRenew,
            bool setAsAdmin,
            Guid? renewCertificateId,
            CancellationToken cancellationToken)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppContext>();
            var certRepo = scope.ServiceProvider.GetService<CertificateRepository>() ?? new CertificateRepository(db);
            var settingsRepo = scope.ServiceProvider.GetRequiredService<SettingsRepository>();

            TlsCertificate entity;
            if (renewCertificateId.HasValue)
            {
                entity = await certRepo.GetByIdAsync(renewCertificateId.Value, cancellationToken).ConfigureAwait(false)
                    ?? new TlsCertificate();
            }
            else
            {
                entity = new TlsCertificate();
            }

            entity.Domain = string.Join(", ", targets);
            entity.Pem = pem;
            entity.Format = "pfx";
            entity.IssuedAtUtc = parsed.NotBefore.ToUniversalTime();
            entity.ExpiresAtUtc = parsed.NotAfter.ToUniversalTime();
            entity.ChallengeType = challengeType;
            entity.Environment = environment;
            entity.AutoRenew = autoRenew;

            if (renewCertificateId.HasValue && await certRepo.GetByIdAsync(renewCertificateId.Value, cancellationToken).ConfigureAwait(false) is not null)
            {
                await certRepo.UpdateAsync(entity, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await certRepo.AddAsync(entity, cancellationToken).ConfigureAwait(false);
            }

            if (setAsAdmin)
            {
                await settingsRepo.Write(CertificateService.AdminCertificateIdSettingKey, entity.Id.ToString()).ConfigureAwait(false);
            }

            return entity;
        }

        private async Task<AcmeContext> CreateAcmeContextAsync(string environment, string? email, bool forceNewAccount = false)
        {
            var isStaging = string.Equals(environment, "staging", StringComparison.OrdinalIgnoreCase);
            var directoryUri = isStaging ? WellKnownServers.LetsEncryptStagingV2 : WellKnownServers.LetsEncryptV2;
            var accountKeySetting = isStaging ? "acme_account_pem_staging" : "acme_account_pem_production";

            await using var scope = serviceProvider.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();

            if (!forceNewAccount)
            {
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
            }

            var acme = new AcmeContext(directoryUri);
            var contacts = string.IsNullOrWhiteSpace(email)
                ? Array.Empty<string>()
                : [$"mailto:{email.Trim()}"];

            await acme.NewAccount(contacts, termsOfServiceAgreed: true).ConfigureAwait(false);
            await settings.Write(accountKeySetting, acme.AccountKey.ToPem()).ConfigureAwait(false);
            return acme;
        }

        private IReadOnlyList<string> ExpandDefaultSans(
            IReadOnlyList<string> targets,
            string challengeType,
            AcmeSettingsDto config)
        {
            var expanded = new List<string>(targets);
            var seen = new HashSet<string>(targets, StringComparer.OrdinalIgnoreCase);

            var allIps = targets.Count > 0 && targets.All(t => IPAddress.TryParse(t, out _));
            if (allIps && string.Equals(challengeType, "http-01", StringComparison.OrdinalIgnoreCase))
            {
                // Include all detected public IPv4 + IPv6 addresses as SANs by default.
                var detectedPublic = ResolveAutoOrConfiguredTargets(
                    config with { TargetMode = "auto", ManualIdentifiers = [] });
                foreach (var ip in detectedPublic)
                {
                    if (IPAddress.TryParse(ip, out _) && seen.Add(ip))
                    {
                        expanded.Add(ip);
                    }
                }

                return expanded;
            }

            if (string.Equals(challengeType, "dns-01", StringComparison.OrdinalIgnoreCase))
            {
                // Include *.domain wildcard SAN alongside each bare domain by default.
                foreach (var target in targets)
                {
                    if (IPAddress.TryParse(target, out _) || target.StartsWith("*.", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var wildcard = $"*.{target}";
                    if (seen.Add(wildcard))
                    {
                        expanded.Add(wildcard);
                    }
                }
            }

            return expanded;
        }

        private static bool IsAccountMissingError(AcmeRequestException ex)
        {
            var detail = ex.Error?.Detail ?? ex.Message;
            return detail.Contains("accountDoesNotExist", StringComparison.OrdinalIgnoreCase)
                || (detail.Contains("Account", StringComparison.OrdinalIgnoreCase)
                    && detail.Contains("not found", StringComparison.OrdinalIgnoreCase));
        }

        private static async Task<CertificateChain> FinalizeAndDownloadAsync(
            IOrderContext order,
            IKey certKey,
            CancellationToken cancellationToken)
        {
            // Ensure all authorizations are settled as Valid before calling Finalize.
            var orderState = await WaitForOrderReadyToFinalizeAsync(order, cancellationToken).ConfigureAwait(false);
            if (orderState.Status == OrderStatus.Ready)
            {
                await RetryAcmeConsistencyAsync(
                    () => order.Finalize(new CsrInfo(), certKey),
                    cancellationToken).ConfigureAwait(false);
            }

            // Wait until the order is Valid AND exposes a certificate download URI (prevents Certes null-URI crash).
            for (var attempt = 0; attempt < 30; attempt++)
            {
                orderState = await RetryAcmeConsistencyAsync(() => order.Resource(), cancellationToken).ConfigureAwait(false);
                if (orderState.Status == OrderStatus.Invalid)
                {
                    throw new InvalidOperationException(orderState.Error?.ToString() ?? "ACME order finalization failed.");
                }

                if (orderState.Status == OrderStatus.Valid && orderState.Certificate is not null)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }

            if (orderState.Certificate is null)
            {
                throw new TimeoutException("Timed out waiting for ACME certificate download URL.");
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    // Prefer the alternate chain cross-signed by ISRG Root X1 for compatibility
                    // with older Android devices that do not trust ISRG Root X2 directly.
                    return await order.Download("ISRG Root X1").ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt < 4 && (ex is InvalidOperationException || (ex is AcmeRequestException ae && IsTransientLookupError(ae))))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(600 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private static async Task<Certes.Acme.Resource.Order> WaitForOrderReadyToFinalizeAsync(
            IOrderContext order,
            CancellationToken cancellationToken)
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var state = await RetryAcmeConsistencyAsync(() => order.Resource(), cancellationToken).ConfigureAwait(false);
                if (state.Status is OrderStatus.Ready or OrderStatus.Processing or OrderStatus.Valid or OrderStatus.Invalid)
                {
                    return state;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }

            return await RetryAcmeConsistencyAsync(() => order.Resource(), cancellationToken).ConfigureAwait(false);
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
            var authzs = await RetryAcmeConsistencyAsync(() => order.Authorizations(), cancellationToken).ConfigureAwait(false);
            foreach (var authz in authzs)
            {
                var authzResource = await RetryAcmeConsistencyAsync(() => authz.Resource(), cancellationToken).ConfigureAwait(false);
                if (authzResource.Status == AuthorizationStatus.Valid)
                {
                    continue;
                }

                var challenge = await RetryAcmeConsistencyAsync(() => authz.Http(), cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("ACME server did not offer an HTTP-01 challenge.");

                SetHttpChallenge(challenge.Token, challenge.KeyAuthz);
                try
                {
                    await challenge.Validate().ConfigureAwait(false);
                    await WaitForChallengeAsync(challenge, "HTTP-01", cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    RemoveHttpChallenge(challenge.Token);
                }
            }
        }

        private async Task FulfillDnsAuthorizationsAsync(
            IOrderContext order,
            AcmeContext acme,
            CancellationToken cancellationToken)
        {
            var authzs = await RetryAcmeConsistencyAsync(() => order.Authorizations(), cancellationToken).ConfigureAwait(false);
            var createdRecordIds = new List<Guid>();

            try
            {
                foreach (var authz in authzs)
                {
                    var authzResource = await RetryAcmeConsistencyAsync(() => authz.Resource(), cancellationToken).ConfigureAwait(false);
                    if (authzResource.Status == AuthorizationStatus.Valid)
                    {
                        continue;
                    }

                    var challenge = await RetryAcmeConsistencyAsync(() => authz.Dns(), cancellationToken).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("ACME server did not offer a DNS-01 challenge.");

                    var identifier = authzResource.Identifier.Value;
                    var dnsTxt = acme.AccountKey.DnsTxt(challenge.Token);

                    await using (var scope = serviceProvider.CreateAsyncScope())
                    {
                        var zoneRepo = scope.ServiceProvider.GetRequiredService<DnsZoneRepository>();
                        var recordId = await zoneRepo.AddAcmeChallengeTxtAsync(identifier, dnsTxt, ttl: 60, cancellationToken).ConfigureAwait(false);
                        createdRecordIds.Add(recordId);
                    }

                    // Brief propagation settle inside the in-memory authoritative store before ACME validates
                    await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);

                    await challenge.Validate().ConfigureAwait(false);
                    await WaitForChallengeAsync(challenge, "DNS-01", cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                if (createdRecordIds.Count > 0)
                {
                    await using var cleanupScope = serviceProvider.CreateAsyncScope();
                    var zoneRepo = cleanupScope.ServiceProvider.GetRequiredService<DnsZoneRepository>();
                    foreach (var recordId in createdRecordIds)
                    {
                        await zoneRepo.RemoveAcmeChallengeTxtAsync(recordId, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
        }

        private static async Task<T> RetryAcmeConsistencyAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return await action().ConfigureAwait(false);
                }
                catch (AcmeRequestException ex) when (attempt < 4 && IsTransientLookupError(ex))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private static bool IsTransientLookupError(AcmeRequestException ex)
        {
            var detail = ex.Error?.Detail ?? ex.Message;
            return detail.Contains("No order for ID", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("No such authorization", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("No such challenge", StringComparison.OrdinalIgnoreCase);
        }

        private static async Task WaitForChallengeAsync(IChallengeContext challenge, string challengeLabel, CancellationToken cancellationToken)
        {
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var state = await RetryAcmeConsistencyAsync(() => challenge.Resource(), cancellationToken).ConfigureAwait(false);
                if (state.Status == ChallengeStatus.Valid)
                {
                    return;
                }

                if (state.Status == ChallengeStatus.Invalid)
                {
                    throw new InvalidOperationException(state.Error?.Detail ?? $"ACME {challengeLabel} challenge validation failed.");
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }

            throw new TimeoutException($"Timed out waiting for ACME {challengeLabel} challenge validation.");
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
