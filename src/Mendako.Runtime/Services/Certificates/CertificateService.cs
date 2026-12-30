using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Mendako.Models;
using Mendako.Repositories;
using Microsoft.AspNetCore.Connections;

namespace Mendako.Services
{
    public interface IAcmeRenewalProcessor
    {
        Task ProcessStartupAndRenewalsAsync(CertificateService certificateService, CancellationToken cancellationToken);
    }

    public sealed class CertificateService(
        IServiceProvider serviceProvider,
        ILogger<CertificateService> logger,
        IAcmeRenewalProcessor? acmeService = null,
        CertificateSecretProvider? secretProvider = null) : BackgroundService
    {
        public const string AdminCertificateIdSettingKey = "admin_certificate_id";

        private readonly CertificateSecretProvider _secretProvider = secretProvider ?? new CertificateSecretProvider();
        private CertificateSnapshot _snapshot = CertificateSnapshot.Empty;

        public X509Certificate2? CurrentCertificate => Volatile.Read(ref _snapshot).AdminEntry?.Certificate;

        public Guid? AdminCertificateId => Volatile.Read(ref _snapshot).AdminEntry?.Record.Id;

        public bool IsAcmeCertificate =>
            string.Equals(
                Volatile.Read(ref _snapshot).AdminEntry?.Record.ChallengeType,
                "http-01",
                StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                Volatile.Read(ref _snapshot).AdminEntry?.Record.ChallengeType,
                "dns-01",
                StringComparison.OrdinalIgnoreCase);

        public string GetPfxPassword() => _secretProvider.GetOrCreatePassword();

        public X509Certificate2 LoadCertificate(TlsCertificate record)
        {
            return LoadX509(record.Pem, record.Format, _secretProvider.GetOrCreatePassword());
        }

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await LoadOrCreateCertificateAsync(cancellationToken).ConfigureAwait(false);
            await base.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        public X509Certificate2? SelectCertificate(ConnectionContext? connection, string? hostName)
        {
            var localIp = (connection?.LocalEndPoint as IPEndPoint)?.Address;
            return SelectEntry(hostName, localIp)?.Certificate;
        }

        public SslStreamCertificateContext? SelectCertificateContext(string? hostName, IPAddress? localIp = null)
        {
            return SelectEntry(hostName, localIp)?.SslContext;
        }

        private LoadedCertEntry? SelectEntry(string? hostName, IPAddress? localIp = null)
        {
            var snapshot = Volatile.Read(ref _snapshot);
            if (snapshot.Entries.Count == 0)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(hostName))
            {
                var normalizedHost = hostName.Trim().TrimEnd('.');
                var matched = MatchByHost(snapshot, normalizedHost);
                if (matched is not null)
                {
                    return matched;
                }
            }

            if (localIp is not null)
            {
                var canonicalIp = localIp.IsIPv4MappedToIPv6 ? localIp.MapToIPv4() : localIp;
                if (!IPAddress.IsLoopback(canonicalIp)
                    && !canonicalIp.Equals(IPAddress.Any)
                    && !canonicalIp.Equals(IPAddress.IPv6Any))
                {
                    var ipMatched = MatchByHost(snapshot, canonicalIp.ToString());
                    if (ipMatched is not null)
                    {
                        return ipMatched;
                    }
                }
            }

            var now = DateTime.UtcNow;
            return snapshot.AdminEntry is { } admin && IsCurrent(admin, now)
                ? admin
                : snapshot.Entries.FirstOrDefault(e => IsCurrent(e, now)) ?? snapshot.AdminEntry ?? snapshot.Entries[0];
        }

        public Task LoadOrCreateCertificateAsync() => LoadOrCreateCertificateAsync(CancellationToken.None);

        public async Task LoadOrCreateCertificateAsync(CancellationToken cancellationToken)
        {
            await ReloadSnapshotAsync(ensureFallback: true, cancellationToken).ConfigureAwait(false);
        }

        public async Task ReloadSnapshotAsync(
            bool ensureFallback = true,
            CancellationToken cancellationToken = default)
        {
            var pfxPassword = _secretProvider.GetOrCreatePassword();

            await using var scope = serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppContext>();
            var certRepo = scope.ServiceProvider.GetService<CertificateRepository>() ?? new CertificateRepository(db);
            var settingsRepo = scope.ServiceProvider.GetRequiredService<SettingsRepository>();

            var records = await certRepo.GetAllAsync(cancellationToken).ConfigureAwait(false);
            if (records.Count == 0 && ensureFallback)
            {
                var created = CreateSelfSignedRecord(pfxPassword);
                await certRepo.AddAsync(created, cancellationToken).ConfigureAwait(false);
                await settingsRepo.Write(AdminCertificateIdSettingKey, created.Id.ToString()).ConfigureAwait(false);
                records = [created];

                logger.LogInformation(
                    "Generated default self-signed TLS certificate (PFX) for '{Domain}' with id {Id}.",
                    created.Domain,
                    created.Id);
            }

            var adminIdRaw = await settingsRepo.Read(AdminCertificateIdSettingKey).ConfigureAwait(false);
            Guid? adminId = Guid.TryParse(adminIdRaw, out var parsedAdminId) ? parsedAdminId : null;

            var loadedEntries = await BuildLoadedEntriesAsync(records, certRepo, pfxPassword, cancellationToken).ConfigureAwait(false);
            var adminEntry = loadedEntries.FirstOrDefault(e => adminId.HasValue && e.Record.Id == adminId.Value)
                ?? loadedEntries.FirstOrDefault();

            if (adminEntry is not null && (!adminId.HasValue || adminEntry.Record.Id != adminId.Value))
            {
                await settingsRepo.Write(AdminCertificateIdSettingKey, adminEntry.Record.Id.ToString()).ConfigureAwait(false);
            }

            SyncIntermediateUserStore(loadedEntries);
            Interlocked.Exchange(ref _snapshot, new CertificateSnapshot(loadedEntries, adminEntry));
        }

        public async Task SetAdminCertificateAsync(Guid certificateId, CancellationToken cancellationToken = default)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppContext>();
            var certRepo = scope.ServiceProvider.GetService<CertificateRepository>() ?? new CertificateRepository(db);
            var settingsRepo = scope.ServiceProvider.GetRequiredService<SettingsRepository>();

            var record = await certRepo.GetByIdAsync(certificateId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Certificate '{certificateId}' was not found.");

            await settingsRepo.Write(AdminCertificateIdSettingKey, record.Id.ToString()).ConfigureAwait(false);
            await ReloadSnapshotAsync(ensureFallback: true, cancellationToken).ConfigureAwait(false);
        }

        public async Task<TlsCertificate> EnsureSelfSignedAdminAsync(CancellationToken cancellationToken = default)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppContext>();
            var certRepo = scope.ServiceProvider.GetService<CertificateRepository>() ?? new CertificateRepository(db);
            var settingsRepo = scope.ServiceProvider.GetRequiredService<SettingsRepository>();

            var existing = (await certRepo.GetAllAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(c => string.Equals(c.ChallengeType, "self-signed", StringComparison.OrdinalIgnoreCase));

            if (existing is null)
            {
                existing = CreateSelfSignedRecord(_secretProvider.GetOrCreatePassword());
                await certRepo.AddAsync(existing, cancellationToken).ConfigureAwait(false);
            }

            await settingsRepo.Write(AdminCertificateIdSettingKey, existing.Id.ToString()).ConfigureAwait(false);
            await ReloadSnapshotAsync(ensureFallback: true, cancellationToken).ConfigureAwait(false);
            return existing;
        }

        public static X509Certificate2Collection LoadX509Collection(
            string material,
            string format = "pfx",
            string? password = null,
            X509KeyStorageFlags keyStorageFlags = X509KeyStorageFlags.DefaultKeySet)
        {
            if (string.Equals(format, "pfx", StringComparison.OrdinalIgnoreCase))
            {
                var pfxBytes = Convert.FromBase64String(material.Trim());
                return X509CertificateLoader.LoadPkcs12Collection(
                    pfxBytes,
                    string.IsNullOrEmpty(password) ? ReadOnlySpan<char>.Empty : password.AsSpan(),
                    keyStorageFlags);
            }

            var collection = new X509Certificate2Collection();
            collection.ImportFromPem(material);
            using var raw = X509Certificate2.CreateFromPem(material, material);
            var exported = raw.Export(X509ContentType.Pfx, password);
            var leafWithKey = X509CertificateLoader.LoadPkcs12(
                exported,
                string.IsNullOrEmpty(password) ? ReadOnlySpan<char>.Empty : password.AsSpan(),
                keyStorageFlags);

            var result = new X509Certificate2Collection { leafWithKey };
            foreach (var cert in collection)
            {
                if (!string.Equals(cert.Thumbprint, leafWithKey.Thumbprint, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(cert);
                }
                else
                {
                    cert.Dispose();
                }
            }

            return result;
        }

        public static X509Certificate2 LoadX509(
            string material,
            string format = "pfx",
            string? password = null,
            X509KeyStorageFlags keyStorageFlags = X509KeyStorageFlags.DefaultKeySet)
        {
            var collection = LoadX509Collection(material, format, password, keyStorageFlags);
            X509Certificate2? leaf = null;
            foreach (var cert in collection)
            {
                if (leaf is null && cert.HasPrivateKey)
                {
                    leaf = cert;
                }
                else
                {
                    cert.Dispose();
                }
            }

            return leaf ?? throw new InvalidOperationException("PFX does not contain a certificate with a private key.");
        }

        public static IReadOnlyList<string> ExtractSans(X509Certificate2? cert)
        {
            if (cert is null)
            {
                return [];
            }

            var results = new List<string>();
            foreach (var ext in cert.Extensions)
            {
                if (ext is X509SubjectAlternativeNameExtension san)
                {
                    results.AddRange(san.EnumerateDnsNames());
                    results.AddRange(san.EnumerateIPAddresses().Select(ip => ip.ToString()));
                }
            }

            return results.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (acmeService is null)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
                {
                    logger.LogDebug(ex, "CertificateService background loop stopped.");
                }

                return;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken).ConfigureAwait(false);
                while (!stoppingToken.IsCancellationRequested)
                {
                    await acmeService.ProcessStartupAndRenewalsAsync(this, stoppingToken).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "CertificateService background loop stopped.");
            }
        }

        private async Task<List<LoadedCertEntry>> BuildLoadedEntriesAsync(
            IReadOnlyList<TlsCertificate> records,
            CertificateRepository certRepo,
            string pfxPassword,
            CancellationToken cancellationToken)
        {
            var entries = new List<LoadedCertEntry>();
            foreach (var record in records)
            {
                try
                {
                    var collection = await LoadOrMigrateCollectionAsync(record, certRepo, pfxPassword, cancellationToken)
                        .ConfigureAwait(false);
                    var entry = CreateLoadedEntry(record, collection);
                    logger.LogInformation(
                        "Loaded certificate '{Domain}' with {InputCount} input intermediate(s) and {CtxCount} TLS chain intermediate(s): [{Chain}].",
                        record.Domain,
                        entry.Intermediates.Count,
                        entry.SslContext.IntermediateCertificates.Count,
                        string.Join(" -> ", entry.SslContext.IntermediateCertificates.Select(c => c.GetNameInfo(X509NameType.SimpleName, forIssuer: false))));
                    entries.Add(entry);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to load certificate '{Id}' ({Domain}).", record.Id, record.Domain);
                }
            }

            return entries;
        }

        private const string IsrgRootX2ByX1Pem = """
            -----BEGIN CERTIFICATE-----
            MIIEcDCCAligAwIBAgIQbI8dxyfHEX97r4U6yYD5zTANBgkqhkiG9w0BAQsFADBP
            MQswCQYDVQQGEwJVUzEpMCcGA1UEChMgSW50ZXJuZXQgU2VjdXJpdHkgUmVzZWFy
            Y2ggR3JvdXAxFTATBgNVBAMTDElTUkcgUm9vdCBYMTAeFw0yNjA1MTMwMDAwMDBa
            Fw0zMjA5MDIyMzU5NTlaME8xCzAJBgNVBAYTAlVTMSkwJwYDVQQKEyBJbnRlcm5l
            dCBTZWN1cml0eSBSZXNlYXJjaCBHcm91cDEVMBMGA1UEAxMMSVNSRyBSb290IFgy
            MHYwEAYHKoZIzj0CAQYFK4EEACIDYgAEzZvVn4CDCuwJSvMWSj5cz3es3mcFDR0H
            ttwW+1qLFNvicWDEukWVEYmO6gbf9yoWHKS5xcUy4APgHoIYOIvXRdgKam7mAHf7
            AlF9ItgKbppbd9/w+kHsOdx1ymgHDB/qo4H1MIHyMA4GA1UdDwEB/wQEAwIBBjAd
            BgNVHSUEFjAUBggrBgEFBQcDAQYIKwYBBQUHAwIwDwYDVR0TAQH/BAUwAwEB/zAd
            BgNVHQ4EFgQUfEKWrt5LSDv6kviejM9ti6lyN5UwHwYDVR0jBBgwFoAUebRZ5nu2
            5eQBc4AIiMgaWPbpm24wMgYIKwYBBQUHAQEEJjAkMCIGCCsGAQUFBzAChhZodHRw
            Oi8veDEuaS5sZW5jci5vcmcvMBMGA1UdIAQMMAowCAYGZ4EMAQIBMCcGA1UdHwQg
            MB4wHKAaoBiGFmh0dHA6Ly94MS5jLmxlbmNyLm9yZy8wDQYJKoZIhvcNAQELBQAD
            ggIBAD2/e9frmMxNpCV03qUHegg+MV2wz9644YoXdqtH8RyWYcBO7xfjjGEXdU1e
            /o0OkEFiynUCOSIk/vLLo7ttz6CPAeNlWfC0XNkoGeWgK6jjXvozBaGuGH5n0Ufo
            shMeWTuURqNN5G00sSXDTBrpp2+mgvdZQjb8K11TYMA25QA+YHNfbIEL0BniAhKS
            2gsnJjSzrdZLI+EZ7SEyqdR2rkjd1KutLDU+n3TFyxjniZVGur4YlhMP3mY/dV95
            IruAkkjOZier6hGBdEgZXXvaCz9u9iVEadsIE75pAGL8oHV5vxdARDiotRpul1IN
            /UZwzAbrfUFcw1HkAcYD/mlZfnQ2ieCF2MS7j3Vhv7JPDKp45fmykmzYNSrumRW0
            upFFKDBOoF7hsOb7oLyHS+Uft6jOUfOrogj8YUx38hKb2K20r42OgsSdDdxdeYWc
            MS3Sb6mwJeSZEYxJ2gaXnDSPaKhhrNkYwljyVQyr4Nq+MEJytXNTnHqaAcrNwZlV
            pcJL1KBnMrMjP7eanvUwL3FYj3cF17jtboLt7gLoi4+2rWZFvn+w54jmd/FIuhhZ
            cEaU/wvU6BUNMtcVquVGHp7itQeDth5j+XL3j4WJ2SABwzUl6OeYdgpIt/ITZa+p
            TT0mQ/r5XyA4MEAiabn7XJjvCERlF2dcn2wqJw+CreTkkQ2R
            -----END CERTIFICATE-----
            """;

        private static LoadedCertEntry CreateLoadedEntry(TlsCertificate record, X509Certificate2Collection collection)
        {
            X509Certificate2? leaf = null;
            var intermediates = new X509Certificate2Collection();

            foreach (var item in collection)
            {
                if (leaf is null && item.HasPrivateKey)
                {
                    leaf = item;
                }
                else
                {
                    intermediates.Add(item);
                }
            }

            if (leaf is null)
            {
                throw new InvalidOperationException($"Certificate '{record.Id}' has no private key.");
            }

            // Append Let's Encrypt ISRG Root X2 (cross-signed by ISRG Root X1) for Gen-Y chains
            // so older Android clients that do not trust ISRG Root X2 directly can validate TLS/DoT.
            EnsureIsrgRootX2CrossSign(intermediates);

            var sslContext = SslStreamCertificateContext.Create(
                leaf,
                additionalCertificates: intermediates.Count > 0 ? intermediates : null,
                offline: true);
            var patterns = BuildPatterns(record.Domain, leaf);
            return new LoadedCertEntry(record, leaf, intermediates, sslContext, patterns);
        }

        private static void EnsureIsrgRootX2CrossSign(X509Certificate2Collection intermediates)
        {
            var needsRootX2ByX1 = false;
            var hasRootX2ByX1 = false;

            foreach (var cert in intermediates)
            {
                if (cert.Subject.Contains("CN=ISRG Root X2", StringComparison.OrdinalIgnoreCase)
                    && cert.Issuer.Contains("CN=ISRG Root X1", StringComparison.OrdinalIgnoreCase))
                {
                    hasRootX2ByX1 = true;
                    break;
                }

                if (cert.Issuer.Contains("CN=ISRG Root X2", StringComparison.OrdinalIgnoreCase))
                {
                    needsRootX2ByX1 = true;
                }
            }

            if (needsRootX2ByX1 && !hasRootX2ByX1)
            {
                intermediates.Add(X509Certificate2.CreateFromPem(IsrgRootX2ByX1Pem));
            }
        }

        private async Task<X509Certificate2Collection> LoadOrMigrateCollectionAsync(
            TlsCertificate record,
            CertificateRepository certRepo,
            string pfxPassword,
            CancellationToken cancellationToken)
        {
            if (string.Equals(record.Format, "pfx", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    return LoadX509Collection(record.Pem, "pfx", pfxPassword);
                }
                catch (CryptographicException) when (!string.IsNullOrEmpty(pfxPassword))
                {
                    var unencrypted = LoadX509Collection(record.Pem, "pfx", null, X509KeyStorageFlags.Exportable);
                    try
                    {
                        var encryptedBytes = unencrypted.Export(X509ContentType.Pfx, pfxPassword)
                            ?? throw new InvalidOperationException("Failed to export encrypted PFX.");
                        var encryptedBase64 = Convert.ToBase64String(encryptedBytes);
                        await PersistMigratedPfxAsync(record.Id, encryptedBase64, certRepo, cancellationToken)
                            .ConfigureAwait(false);
                        record.Pem = encryptedBase64;
                        return LoadX509Collection(encryptedBase64, "pfx", pfxPassword);
                    }
                    finally
                    {
                        DisposeCollection(unencrypted);
                    }
                }
            }

            var raw = LoadX509Collection(record.Pem, record.Format, null, X509KeyStorageFlags.Exportable);
            try
            {
                var migratedBytes = raw.Export(X509ContentType.Pfx, pfxPassword)
                    ?? throw new InvalidOperationException("Failed to export encrypted PFX.");
                var migratedBase64 = Convert.ToBase64String(migratedBytes);
                await PersistMigratedPfxAsync(record.Id, migratedBase64, certRepo, cancellationToken)
                    .ConfigureAwait(false);
                record.Pem = migratedBase64;
                record.Format = "pfx";
                return LoadX509Collection(migratedBase64, "pfx", pfxPassword);
            }
            finally
            {
                DisposeCollection(raw);
            }
        }

        private static void DisposeCollection(X509Certificate2Collection collection)
        {
            foreach (var cert in collection)
            {
                cert.Dispose();
            }
        }

        private async Task PersistMigratedPfxAsync(
            Guid id,
            string pfxBase64,
            CertificateRepository certRepo,
            CancellationToken cancellationToken)
        {
            var tracked = await certRepo.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            if (tracked is null)
            {
                return;
            }

            tracked.Pem = pfxBase64;
            tracked.Format = "pfx";
            await certRepo.UpdateAsync(tracked, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Migrated certificate '{Id}' ({Domain}) to password-protected PFX.", id, tracked.Domain);
        }

        private static IReadOnlyList<string> BuildPatterns(string domainField, X509Certificate2 cert)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in domainField.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
            {
                set.Add(part.Trim().TrimEnd('.'));
            }

            foreach (var san in ExtractSans(cert))
            {
                set.Add(san.Trim().TrimEnd('.'));
            }

            return set.ToList();
        }

        private static bool IsCurrent(LoadedCertEntry entry, DateTime now) =>
            entry.Certificate.NotBefore.ToUniversalTime() <= now && now < entry.Certificate.NotAfter.ToUniversalTime();

        private static LoadedCertEntry? MatchByHost(CertificateSnapshot snapshot, string host)
        {
            var now = DateTime.UtcNow;
            var candidates = snapshot.Entries.Where(e => IsCurrent(e, now)).ToList();
            if (candidates.Count == 0)
            {
                candidates = snapshot.Entries.ToList();
            }

            if (snapshot.AdminEntry is not null
                && candidates.Contains(snapshot.AdminEntry)
                && snapshot.AdminEntry.Patterns.Any(p => string.Equals(p, host, StringComparison.OrdinalIgnoreCase)))
            {
                return snapshot.AdminEntry;
            }

            var exactMatch = candidates.FirstOrDefault(e =>
                e.Patterns.Any(p => string.Equals(p, host, StringComparison.OrdinalIgnoreCase)));
            if (exactMatch is not null)
            {
                return exactMatch;
            }

            if (snapshot.AdminEntry is not null
                && candidates.Contains(snapshot.AdminEntry)
                && snapshot.AdminEntry.Patterns.Any(p => IsWildcardMatch(p, host)))
            {
                return snapshot.AdminEntry;
            }

            return candidates
                .SelectMany(e => e.Patterns
                    .Where(p => IsWildcardMatch(p, host))
                    .Select(p => (Entry: e, Length: p.Length)))
                .OrderByDescending(x => x.Length)
                .Select(x => x.Entry)
                .FirstOrDefault();
        }

        private static bool IsWildcardMatch(string pattern, string host)
        {
            if (!pattern.StartsWith("*.", StringComparison.Ordinal) || pattern.Length <= 2)
            {
                return false;
            }

            var suffix = pattern[1..];
            if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || host.Length <= suffix.Length)
            {
                return false;
            }

            var label = host[..^suffix.Length];
            return !label.Contains('.', StringComparison.Ordinal);
        }

        private TlsCertificate CreateSelfSignedRecord(string pfxPassword)
        {
            var now = DateTimeOffset.UtcNow;
            var expires = now.AddYears(1);

#pragma warning disable SYSLIB5006 // Type is for evaluation purposes only and is subject to change or removal in future updates.
            if (MLDsa.IsSupported)
            {
                using var mldsa = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa87);
                var request = new CertificateRequest(new X500DistinguishedName("CN=localhost"), mldsa);
                AddServerExtensions(request);

                using var ephemeral = request.CreateSelfSigned(now.AddDays(-1), expires);
                var pfxBase64 = Convert.ToBase64String(ephemeral.Export(X509ContentType.Pfx, pfxPassword));
                return new TlsCertificate
                {
                    Domain = "localhost",
                    Pem = pfxBase64,
                    Format = "pfx",
                    IssuedAtUtc = ephemeral.NotBefore.ToUniversalTime(),
                    ExpiresAtUtc = ephemeral.NotAfter.ToUniversalTime(),
                    ChallengeType = "self-signed",
                    Environment = "self-signed",
                    AutoRenew = false,
                };
            }
#pragma warning restore SYSLIB5006

            logger.LogWarning("ML-DSA is not supported by the current OS/OpenSSL environment; falling back to ECDSA P-256.");

            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var fallbackRequest = new CertificateRequest("CN=localhost", ecdsa, HashAlgorithmName.SHA256);
            AddServerExtensions(fallbackRequest);

            using var fallbackEphemeral = fallbackRequest.CreateSelfSigned(now.AddDays(-1), expires);
            var fallbackPfxBase64 = Convert.ToBase64String(fallbackEphemeral.Export(X509ContentType.Pfx, pfxPassword));

            return new TlsCertificate
            {
                Domain = "localhost",
                Pem = fallbackPfxBase64,
                Format = "pfx",
                IssuedAtUtc = fallbackEphemeral.NotBefore.ToUniversalTime(),
                ExpiresAtUtc = fallbackEphemeral.NotAfter.ToUniversalTime(),
                ChallengeType = "self-signed",
                Environment = "self-signed",
                AutoRenew = false,
            };
        }

        private static void AddServerExtensions(CertificateRequest request)
        {
            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(false, false, 0, false));
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    [new Oid("1.3.6.1.5.5.7.3.1")],
                    critical: false));

            var sanBuilder = new SubjectAlternativeNameBuilder();
            sanBuilder.AddDnsName("localhost");
            sanBuilder.AddDnsName("*.localhost");
            sanBuilder.AddIpAddress(IPAddress.Loopback);
            sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);
            request.CertificateExtensions.Add(sanBuilder.Build());
        }

        private void SyncIntermediateUserStore(IReadOnlyList<LoadedCertEntry> entries)
        {
            var intermediates = entries
                .SelectMany(e => e.Intermediates)
                .DistinctBy(c => c.Thumbprint, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (intermediates.Count == 0)
            {
                return;
            }

            try
            {
                using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                var existing = store.Certificates
                    .Select(c => c.Thumbprint)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var cert in intermediates.Where(c => !existing.Contains(c.Thumbprint)))
                {
                    store.Add(cert);
                }
            }
            catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Unable to sync intermediate CA certificates to CurrentUser CA store.");
            }
        }

        private sealed record LoadedCertEntry(
            TlsCertificate Record,
            X509Certificate2 Certificate,
            X509Certificate2Collection Intermediates,
            SslStreamCertificateContext SslContext,
            IReadOnlyList<string> Patterns);

        private sealed record CertificateSnapshot(
            IReadOnlyList<LoadedCertEntry> Entries,
            LoadedCertEntry? AdminEntry)
        {
            public static CertificateSnapshot Empty { get; } = new([], null);
        }
    }
}
