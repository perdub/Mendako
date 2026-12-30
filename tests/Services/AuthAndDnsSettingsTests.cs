using System.Globalization;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Endpoints;
using Mendako.Models;
using Mendako.Repositories;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Mendako.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using AppContext = Mendako.AppContext;

namespace tests.Services
{
    public class AuthAndDnsSettingsTests
    {
        [Fact]
        public async Task AuthService_Argon2SetupLoginChangePassword_AndFastCookieVerification()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-auth-tests-{Guid.NewGuid():N}.db");

            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={tempDbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddSingleton<AuthService>();

                using var provider = services.BuildServiceProvider();
                await using (var scope = provider.CreateAsyncScope())
                {
                    await scope.ServiceProvider.GetRequiredService<AppContext>().Database.EnsureCreatedAsync();
                }

                var auth = provider.GetRequiredService<AuthService>();
                await auth.InitializeAsync();
                Assert.False(auth.IsConfigured);

                var setupToken = await auth.SetupPasswordAsync("secret-pass-1");
                Assert.True(auth.IsConfigured);
                Assert.True(auth.ValidateSessionToken(setupToken));
                Assert.False(auth.ValidateSessionToken("invalid.token.sig"));

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    auth.SetupPasswordAsync("another-pass"));

                Assert.Null(await auth.LoginAsync("wrong-password"));
                var loginToken = await auth.LoginAsync("secret-pass-1");
                Assert.NotNull(loginToken);
                Assert.True(auth.ValidateSessionToken(loginToken));

                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    auth.ChangePasswordAsync("wrong-password", "new-secret-2"));

                var rotatedToken = await auth.ChangePasswordAsync("secret-pass-1", "new-secret-2");
                Assert.True(auth.ValidateSessionToken(rotatedToken));
                Assert.False(auth.ValidateSessionToken(loginToken));
                Assert.Null(await auth.LoginAsync("secret-pass-1"));
                Assert.NotNull(await auth.LoginAsync("new-secret-2"));
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDbPath))
                {
                    File.Delete(tempDbPath);
                }
            }
        }

        [Fact]
        public async Task DnsListenService_ReloadConfigurationAsync_ReadsPlainDohAndLoggingSettings()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-dns-cfg-{Guid.NewGuid():N}.db");

            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={tempDbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddSingleton<ScriptCompiler>();
                services.AddSingleton<ScriptManager<DnsScript>>();
                services.AddSingleton<GraphManager<DnsScript>>();
                services.AddSingleton<DnsListenService>();

                using var provider = services.BuildServiceProvider();
                await using (var scope = provider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.EnsureCreatedAsync();
                    var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
                    await settings.Write("dns_plain_enabled", "false");
                    await settings.Write("dns_dot_enabled", "false");
                    await settings.Write("dns_doq_enabled", "false");
                    await settings.Write("doh_enabled", "false");
                    await settings.Write("dns_query_logging", "false");
                }

                var dnsService = provider.GetRequiredService<DnsListenService>();
                await dnsService.ReloadConfigurationAsync();

                Assert.False(dnsService.IsPlainEnabled);
                Assert.False(dnsService.IsDotEnabled);
                Assert.False(dnsService.IsDoqEnabled);
                Assert.False(dnsService.IsDohEnabled);
                Assert.False(dnsService.IsQueryLoggingEnabled);
                Assert.False(dnsService.IsConsoleQueryLoggingEnabled);

                await using (var scope = provider.CreateAsyncScope())
                {
                    var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
                    await settings.Write("doh_enabled", "true");
                    await settings.Write("dns_query_logging", "true");
                    await settings.Write("dns_console_query_logging", "true");
                }

                await dnsService.ReloadConfigurationAsync();
                Assert.True(dnsService.IsDohEnabled);
                Assert.True(dnsService.IsQueryLoggingEnabled);
                Assert.True(dnsService.IsConsoleQueryLoggingEnabled);

                var queryLogStore = new DnsQueryLogStore();
                var loggedDnsService = new DnsListenService(
                    provider,
                    provider.GetRequiredService<Mendako.Scripts.GraphManager<Mendako.Scripts.Interfaces.DnsScript>>(),
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<DnsListenService>.Instance,
                    queryLogStore: queryLogStore);
                var qMsg = new ARSoft.Tools.Net.Dns.DnsMessage { IsRecursionDesired = true };
                qMsg.Questions.Add(new ARSoft.Tools.Net.Dns.DnsQuestion(
                    ARSoft.Tools.Net.DomainName.Parse("lazy-log.example.com"),
                    ARSoft.Tools.Net.Dns.RecordType.A,
                    ARSoft.Tools.Net.Dns.RecordClass.INet));
                await loggedDnsService.ProcessMessage(qMsg, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 12345));
                var snapshot = queryLogStore.Query(limit: 10);
                Assert.Equal(1, snapshot.TotalCount);
                Assert.Equal("lazy-log.example.com", snapshot.Entries[0].Domain);
                Assert.Equal("DoH", snapshot.Entries[0].Protocol);
                Assert.Equal("A", snapshot.Entries[0].QueryType);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDbPath))
                {
                    File.Delete(tempDbPath);
                }
            }
        }

        [Fact]
        public async Task DnsListenService_ServesDotAndDoqQueries_UsingCertificateServiceSni()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-dns-tls-{Guid.NewGuid():N}.db");
            var tempKeyDir = Path.Combine(Path.GetTempPath(), $"mendako-dns-key-{Guid.NewGuid():N}");

            try
            {
                var dotPort = GetFreeTcpPort();
                var doqPort = GetFreeUdpPort();

                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={tempDbPath}"));
                services.AddScoped<SettingsRepository>();
                services.AddScoped<CertificateRepository>();
                var certConfig = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Certificates:SecretFilePath"] = Path.Combine(tempKeyDir, "pfx.key"),
                    })
                    .Build();
                services.AddSingleton(new CertificateSecretProvider(certConfig));
                services.AddSingleton<CertificateService>();
                services.AddSingleton<ScriptCompiler>();
                services.AddSingleton<ScriptManager<DnsScript>>();
                services.AddSingleton<GraphManager<DnsScript>>();
                services.AddSingleton<DnsListenService>();

                using var provider = services.BuildServiceProvider();
                var secretProvider = provider.GetRequiredService<CertificateSecretProvider>();
                var certService = provider.GetRequiredService<CertificateService>();

                using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var req = new CertificateRequest("CN=dns.example.com", ecdsa, HashAlgorithmName.SHA256);
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName("dns.example.com");
                req.CertificateExtensions.Add(san.Build());
                using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
                var pfxBase64 = Convert.ToBase64String(cert.Export(X509ContentType.Pfx, secretProvider.GetOrCreatePassword()));

                await using (var scope = provider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.EnsureCreatedAsync();

                    var certRepo = scope.ServiceProvider.GetRequiredService<CertificateRepository>();
                    await certRepo.AddAsync(new TlsCertificate
                    {
                        Domain = "dns.example.com",
                        Pem = pfxBase64,
                        Format = "pfx",
                        IssuedAtUtc = cert.NotBefore.ToUniversalTime(),
                        ExpiresAtUtc = cert.NotAfter.ToUniversalTime(),
                        ChallengeType = "manual",
                        Environment = "manual",
                        AutoRenew = false,
                    });

                    var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
                    await settings.Write("dns_listen_address", "127.0.0.1");
                    await settings.Write("dns_plain_enabled", "false");
                    await settings.Write("dns_query_logging", "false");
                    await settings.Write("dns_dot_enabled", "true");
                    await settings.Write("dns_dot_port", dotPort.ToString(CultureInfo.InvariantCulture));
                    await settings.Write("dns_doq_enabled", "true");
                    await settings.Write("dns_doq_port", doqPort.ToString(CultureInfo.InvariantCulture));
                }

                await certService.ReloadSnapshotAsync(ensureFallback: false);
                var dnsService = provider.GetRequiredService<DnsListenService>();
                await dnsService.ReloadConfigurationAsync();

                try
                {
                    Assert.True(dnsService.IsDotEnabled);
                    Assert.True(dnsService.IsDoqEnabled);

                    string? dotPresentedThumbprint = null;
                    var tlsClientTransport = new TlsClientTransport(new SslClientAuthenticationOptions
                    {
                        TargetHost = "dns.example.com",
                        RemoteCertificateValidationCallback = (_, remoteCert, _, _) =>
                        {
                            dotPresentedThumbprint = remoteCert?.GetCertHashString();
                            return string.Equals(dotPresentedThumbprint, cert.Thumbprint, StringComparison.OrdinalIgnoreCase);
                        },
                    }, dotPort);
                    var tlsClient = new DnsClient([IPAddress.Loopback], [tlsClientTransport], false, 10_000);
                    var dotResponse = await tlsClient.ResolveAsync(DomainName.Parse("example.com"), RecordType.A);
                    Assert.NotNull(dotResponse);
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    using var socket = new TcpClient();
                    await socket.ConnectAsync(IPAddress.Loopback, dotPort, deadline.Token);
                    await using var stream = new SslStream(socket.GetStream(), false,
                        (_, peer, _, _) => peer?.GetCertHashString() == cert.Thumbprint);
                    await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "dns.example.com",
                    }, deadline.Token);
                    async Task CheckSessionAsync(byte id)
                    {
                        // DNS over TCP length prefix followed by an A question for example.com.
                        byte[] query = [0, 29, 0, id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0,
                            7, 101, 120, 97, 109, 112, 108, 101, 3, 99, 111, 109, 0, 0, 1, 0, 1];
                        await stream.WriteAsync(query, deadline.Token);
                        byte[] prefix = new byte[2];
                        await stream.ReadExactlyAsync(prefix, deadline.Token);
                        byte[] answer = new byte[System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(prefix)];
                        await stream.ReadExactlyAsync(answer, deadline.Token);
                        Assert.True(answer.Length >= 12);
                        Assert.Equal(id, answer[1]);
                        Assert.True((answer[2] & 0x80) != 0);
                    }
                    await CheckSessionAsync(1);
                    await using (var loggingScope = provider.CreateAsyncScope())
                    {
                        await loggingScope.ServiceProvider.GetRequiredService<SettingsRepository>()
                            .Write("dns_query_logging", "true");
                    }
                    await dnsService.ReloadConfigurationAsync();
                    await CheckSessionAsync(2);
                    Assert.Equal(cert.Thumbprint, dotPresentedThumbprint, ignoreCase: true);

                    if ((OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                        && QuicListener.IsSupported)
                    {
                        string? doqPresentedThumbprint = null;
                        var quicClientTransport = new QuicClientTransport(new SslClientAuthenticationOptions
                        {
                            TargetHost = "dns.example.com",
                            RemoteCertificateValidationCallback = (_, remoteCert, _, _) =>
                            {
                                doqPresentedThumbprint = remoteCert?.GetCertHashString();
                                return true;
                            },
                        }, doqPort);
                        var quicClient = new DnsClient([IPAddress.Loopback], [quicClientTransport], false, 10_000);
                        DnsMessage? doqResponse = null;
                        for (var attempt = 0; attempt < 3 && doqResponse is null; attempt++)
                        {
                            doqResponse = await quicClient.ResolveAsync(DomainName.Parse("example.com"), RecordType.A);
                            if (doqResponse is null && attempt < 2)
                            {
                                await Task.Delay(300);
                            }
                        }
                        Assert.NotNull(doqResponse);
                        Assert.Equal(cert.Thumbprint, doqPresentedThumbprint, ignoreCase: true);
                    }
                }
                finally
                {
                    await dnsService.StopAsync(CancellationToken.None);
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDbPath))
                {
                    File.Delete(tempDbPath);
                }
                if (Directory.Exists(tempKeyDir))
                {
                    Directory.Delete(tempKeyDir, recursive: true);
                }
            }
        }

        private static int GetFreeTcpPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static int GetFreeUdpPort()
        {
            using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            return ((IPEndPoint)client.Client.LocalEndPoint!).Port;
        }

        [Fact]
        public async Task DnsOverHttpsEndpoints_ServesDnsJsonQueries_AndRecordsQueryLog()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-doh-json-{Guid.NewGuid():N}.db");

            try
            {
                var port = GetFreeTcpPort();
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    EnvironmentName = "Production",
                });
                builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
                builder.Services.AddDbContext<AppContext>(o => o.UseSqlite($"Data Source={tempDbPath}"));
                builder.Services.AddScoped<SettingsRepository>();
                builder.Services.AddSingleton<ScriptCompiler>();
                builder.Services.AddSingleton<ScriptManager<DnsScript>>();
                builder.Services.AddSingleton<GraphManager<DnsScript>>();
                builder.Services.AddSingleton<DnsQueryLogStore>();
                builder.Services.AddSingleton<DnsListenService>();

                await using var app = builder.Build();
                await using (var scope = app.Services.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.EnsureCreatedAsync();
                    var settings = scope.ServiceProvider.GetRequiredService<SettingsRepository>();
                    await settings.Write("dns_plain_enabled", "false");
                    await settings.Write("dns_dot_enabled", "false");
                    await settings.Write("dns_doq_enabled", "false");
                    await settings.Write("doh_enabled", "true");
                    await settings.Write("dns_query_logging", "true");
                }

                app.Services.GetRequiredService<ScriptManager<DnsScript>>().FindAllPlugins();
                await app.Services.GetRequiredService<GraphManager<DnsScript>>().LoadFromDb();
                await app.Services.GetRequiredService<DnsListenService>().ReloadConfigurationAsync();

                app.UseRouting();
                app.MapDoH();
                await app.StartAsync();

                try
                {
                    using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
                    using var req = new HttpRequestMessage(HttpMethod.Get, "/dns-query?name=cloudflare.com&type=A");
                    req.Headers.Add("Accept", "application/dns-json");

                    using var resp = await http.SendAsync(req);
                    Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                    Assert.Equal("application/dns-json", resp.Content.Headers.ContentType?.MediaType);

                    var json = await resp.Content.ReadAsStringAsync();
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    Assert.True(doc.RootElement.TryGetProperty("Status", out _));
                    Assert.True(doc.RootElement.TryGetProperty("Question", out var qArr));
                    Assert.Equal(1, qArr.GetArrayLength());
                    Assert.Equal("cloudflare.com.", qArr[0].GetProperty("name").GetString());

                    var store = app.Services.GetRequiredService<DnsQueryLogStore>();
                    var snap = store.Query(limit: 10);
                    Assert.Contains(snap.Entries, e => e.Domain == "cloudflare.com" && e.Protocol == "DoH");
                }
                finally
                {
                    await app.Services.GetRequiredService<DnsListenService>().StopAsync(CancellationToken.None);
                    await app.StopAsync();
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDbPath))
                {
                    File.Delete(tempDbPath);
                }
            }
        }
    }
}
