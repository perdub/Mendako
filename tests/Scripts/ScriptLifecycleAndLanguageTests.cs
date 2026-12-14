using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Mendako.DTOs;
using Mendako.Endpoints;
using Mendako.Middleware;
using Mendako.Models;
using Mendako.Scripts;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using Mendako.Scripts.Source;
using Mendako.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AppContext = Mendako.AppContext;
using Compiler = Mendako.Scripts.ScriptCompiler;

namespace tests.Scripts
{
    public class ScriptLifecycleAndLanguageTests
    {
        private const string SamplePluginCode = """
            public class DynamicTestFilterScript : DnsScript
            {
                [Property(Name = "Tag", Description = "Test tag")]
                public string Tag { get; set; } = "default-tag";

                public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
                {
                    var domain = dnsContext.Domain;
                    if (!string.IsNullOrEmpty(domain) && Next is not null)
                    {
                        await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            """;

        [Fact]
        public void ScriptCompiler_CachesByHash_ReusesDiskCache_AndUnloadsCollectibleAssembly()
        {
            var tempCacheDir = Path.Combine(Path.GetTempPath(), $"mendako-asm-{Guid.NewGuid():N}");
            try
            {
                var compiler = new Compiler(NullLogger<Compiler>.Instance, tempCacheDir);
                var scriptId = Guid.NewGuid();

                var (asm1, hash1, fromCache1) = compiler.LoadOrReplaceScript(scriptId, SamplePluginCode, useCache: true);
                Assert.False(fromCache1);
                Assert.True(File.Exists(Path.Combine(tempCacheDir, $"{hash1}.dll")));
                Assert.Contains(asm1, compiler.GetLoadedAssemblies());

                var (asm2, hash2, fromCache2) = compiler.LoadOrReplaceScript(scriptId, SamplePluginCode, useCache: true);
                Assert.True(fromCache2);
                Assert.Equal(hash1, hash2);
                Assert.Contains(asm2, compiler.GetLoadedAssemblies());

                Assert.True(compiler.UnloadScript(scriptId));
                Assert.Empty(compiler.GetLoadedAssemblies());
            }
            finally
            {
                if (Directory.Exists(tempCacheDir))
                {
                    Directory.Delete(tempCacheDir, recursive: true);
                }
            }
        }

        [Fact]
        public async Task ScriptCompiler_LoadAllFromDb_EnablesDiscoveryAndMissingPlaceholderRoundTrip()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"mendako-scriptdb-{Guid.NewGuid():N}.db");
            var tempCacheDir = Path.Combine(Path.GetTempPath(), $"mendako-asm-{Guid.NewGuid():N}");

            try
            {
                var sourceId = Guid.NewGuid();
                var versionId = Guid.NewGuid();

                var compiler = new Compiler(NullLogger<Compiler>.Instance, tempCacheDir);
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppContext>(options => options.UseSqlite($"Data Source={tempDbPath}"));
                services.AddSingleton(compiler);
                services.AddSingleton<ScriptManager<DnsScript>>();
                services.AddSingleton<GraphManager<DnsScript>>();

                using var provider = services.BuildServiceProvider();
                await using (var scope = provider.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                    await db.Database.EnsureCreatedAsync();

                    var source = new LocalScriptSource
                    {
                        Id = sourceId,
                        ScriptName = "DynamicTestFilterScript.cs",
                        SourceCode = SamplePluginCode,
                        Enabled = true,
                        ActiveVersionId = versionId,
                    };
                    var version = new ScriptVersion
                    {
                        Id = versionId,
                        ScriptSourceId = sourceId,
                        VersionNumber = 1,
                        SourceCode = SamplePluginCode,
                        ContentHash = compiler.ComputeContentHash(SamplePluginCode),
                    };
                    db.LocalScriptSources.Add(source);
                    db.ScriptVersions.Add(version);
                    await db.SaveChangesAsync();
                }

                await compiler.LoadAllFromDbAsync(provider);
                var scriptManager = provider.GetRequiredService<ScriptManager<DnsScript>>();
                scriptManager.FindAllPlugins();
                Assert.True(scriptManager.HasScript("DynamicTestFilterScript"));

                var graphManager = provider.GetRequiredService<GraphManager<DnsScript>>();
                var enter = new DnsEnter();
                var custom = scriptManager.GetScriptInstance("DynamicTestFilterScript");
                custom.GetType().GetProperty("Tag")!.SetValue(custom, "custom-value-42");
                var tail = new DnsGraphNotConfigured { Message = "EndNode" };
                enter.Next = custom;
                custom.Next = tail;

                await graphManager.SaveGraphAsync(new ScriptGraph<DnsScript>(
                    "dns",
                    enter,
                    [new ScriptInstance(enter) { IsEnter = true }, new ScriptInstance(custom), new ScriptInstance(tail)]));

                // Unload custom script: graph should preserve it via MissingScriptPlaceholder
                compiler.UnloadScript(sourceId);
                scriptManager.FindAllPlugins();
                Assert.False(scriptManager.HasScript("DynamicTestFilterScript"));

                var missingGraph = await graphManager.LoadFromDb("dns");
                var dto = PipelineGraphMapper.ToGraphDto(missingGraph);
                var missingNodeDto = Assert.Single(dto.Nodes, n => n.ScriptFullName == "DynamicTestFilterScript");
                Assert.True(missingNodeDto.IsMissing);
                var tagProp = Assert.Single(missingNodeDto.Properties, p => p.Key == "Tag");
                Assert.Equal("custom-value-42", tagProp.Value?.GetString());

                // Saving graph while placeholder is present must preserve node type and properties
                var saveRequest = new SavePipelineGraphRequest(
                    dto.EnterId,
                    dto.Nodes.Select(n => new SavePipelineNodeDto(
                        n.Id,
                        n.ScriptFullName,
                        n.GraphObject,
                        n.Properties.ToDictionary(p => p.Key, p => p.Value),
                        n.Links.ToDictionary(l => l.Key, l => l.TargetId))).ToList());
                var remapped = PipelineGraphMapper.FromSaveRequest("dns", dto.Id, saveRequest, scriptManager);
                await graphManager.SaveGraphAsync(remapped);

                // Reload script -> real node comes back with Tag intact
                compiler.LoadOrReplaceScript(sourceId, SamplePluginCode, useCache: true);
                scriptManager.FindAllPlugins();
                var restoredGraph = await graphManager.LoadFromDb("dns");
                var restoredCustom = Assert.IsType<DnsEnter>(restoredGraph.Enter).Next;
                Assert.NotNull(restoredCustom);
                Assert.Equal("DynamicTestFilterScript", restoredCustom.GetType().FullName);
                Assert.Equal("custom-value-42", restoredCustom.GetType().GetProperty("Tag")!.GetValue(restoredCustom));
                Assert.IsType<DnsGraphNotConfigured>(restoredCustom.Next);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDbPath))
                {
                    File.Delete(tempDbPath);
                }
                if (Directory.Exists(tempCacheDir))
                {
                    Directory.Delete(tempCacheDir, recursive: true);
                }
            }
        }

        [Fact]
        public async Task ScriptLanguageService_ProvidesDiagnosticsCompletionsHoverAndDefinition()
        {
            var langService = new ScriptLanguageService();
            using var session = langService.CreateSession();

            var broken = "public class Broken : DnsScript { public override void Process(DnsContext ctx) { unknownVar = 1; } }";
            var diags = await session.GetDiagnosticsAsync(broken);
            Assert.Contains(diags, d => d.Severity == "error");

            var validForCompletion = """
                public class EditorSample : DnsScript
                {
                    private string Helper() => "ok";

                    public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
                    {
                        var d = dnsContext.Domain;
                        var h = Helper();
                        return ValueTask.CompletedTask;
                    }
                }
                """;
            var cleanDiags = await session.GetDiagnosticsAsync(validForCompletion);
            Assert.DoesNotContain(cleanDiags, d => d.Severity == "error");

            var lines = validForCompletion.Split('\n');
            var dotLineIndex = Array.FindIndex(lines, l => l.Contains("dnsContext.Domain", StringComparison.Ordinal));
            var dotCol = lines[dotLineIndex].IndexOf("Domain", StringComparison.Ordinal) + 1;

            var completions = await session.GetCompletionsAsync(validForCompletion, dotLineIndex + 1, dotCol, ".");
            Assert.Contains(completions, c => string.Equals(c.Label, "Domain", StringComparison.Ordinal));

            var prefixCode = """
                public class PrefixSample : DnsScript
                {
                    public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
                    {
                        Ret
                    }
                }
                """;
            var prefixLines = prefixCode.Split('\n');
            var retIdx = Array.FindIndex(prefixLines, l => l.Contains("Ret", StringComparison.Ordinal));
            var retCol = prefixLines[retIdx].IndexOf("Ret", StringComparison.Ordinal) + 4;
            var prefixCompletions = await session.GetCompletionsAsync(prefixCode, retIdx + 1, retCol, null);
            Assert.Contains(prefixCompletions, c => string.Equals(c.Label, "ReturnCode", StringComparison.Ordinal));

            var hover = await session.GetHoverAsync(validForCompletion, dotLineIndex + 1, dotCol);
            Assert.NotNull(hover);
            Assert.Contains("Domain", hover.Markdown, StringComparison.Ordinal);

            var metadataDef = await session.GetDefinitionAsync(validForCompletion, dotLineIndex + 1, dotCol);
            Assert.NotNull(metadataDef);
            Assert.Equal("metadata", metadataDef.Kind);
            Assert.Contains("Domain", metadataDef.PreviewCode ?? string.Empty, StringComparison.Ordinal);

            var callLineIndex = Array.FindIndex(lines, l => l.Contains("Helper()", StringComparison.Ordinal));
            var callCol = lines[callLineIndex].IndexOf("Helper", StringComparison.Ordinal) + 2;
            var sourceDef = await session.GetDefinitionAsync(validForCompletion, callLineIndex + 1, callCol);
            Assert.NotNull(sourceDef);
            Assert.Equal("source", sourceDef.Kind);
            Assert.Equal(3, sourceDef.StartLine);
        }

        [Fact]
        public async Task ScriptLanguageService_ProvidesSemanticTokensResolveSignatureCodeActionsFormatAndRename()
        {
            var langService = new ScriptLanguageService();
            using var session = langService.CreateSession();

            var ideCode = """
                public class IdeFeatureSample : DnsScript
                {
                    private string _prefix = "x";

                    public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
                    {
                        var text = string.Join(",", dnsContext.Domain, _prefix);
                        return ValueTask.CompletedTask;
                    }
                }
                """;

            // 1. Semantic tokens
            var tokens = await session.GetSemanticTokensAsync(ideCode);
            Assert.True(tokens.Data.Count >= 20);
            Assert.Equal(0, tokens.Data.Count % 5);

            // 2. Completion resolve
            var lines = ideCode.Split('\n');
            var joinLineIdx = Array.FindIndex(lines, l => l.Contains("dnsContext.Domain", StringComparison.Ordinal));
            var domainCol = lines[joinLineIdx].IndexOf("Domain", StringComparison.Ordinal) + 1;
            var completions = await session.GetCompletionsAsync(ideCode, joinLineIdx + 1, domainCol, ".");
            var domainItem = Assert.Single(completions, c => string.Equals(c.Label, "Domain", StringComparison.Ordinal));
            Assert.False(string.IsNullOrEmpty(domainItem.ItemId));
            var resolved = await session.ResolveCompletionAsync(domainItem.ItemId!);
            Assert.NotNull(resolved);
            Assert.Contains("Domain", resolved.Detail ?? string.Empty, StringComparison.Ordinal);

            // 3. Signature help inside string.Join(...)
            var commaCol = lines[joinLineIdx].IndexOf("dnsContext.Domain", StringComparison.Ordinal) + 1;
            var sigHelp = await session.GetSignatureHelpAsync(ideCode, joinLineIdx + 1, commaCol);
            Assert.NotNull(sigHelp);
            Assert.NotEmpty(sigHelp.Signatures);
            Assert.Equal(1, sigHelp.ActiveParameter);

            // 4. Rename local symbol _prefix -> _suffix
            var fieldLineIdx = Array.FindIndex(lines, l => l.Contains("_prefix", StringComparison.Ordinal));
            var fieldCol = lines[fieldLineIdx].IndexOf("_prefix", StringComparison.Ordinal) + 2;
            var renameEdits = await session.GetRenameEditsAsync(ideCode, fieldLineIdx + 1, fieldCol, "_suffix");
            Assert.True(renameEdits.Count >= 2);
            var sourceText = Microsoft.CodeAnalysis.Text.SourceText.From(ideCode);
            var textChanges = renameEdits.Select(e =>
            {
                var start = sourceText.Lines[e.StartLine - 1].Start + (e.StartColumn - 1);
                var end = sourceText.Lines[e.EndLine - 1].Start + (e.EndColumn - 1);
                return new Microsoft.CodeAnalysis.Text.TextChange(
                    Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(start, end),
                    e.NewText);
            });
            var renamedText = sourceText.WithChanges(textChanges).ToString();
            Assert.Contains("_suffix", renamedText, StringComparison.Ordinal);
            Assert.DoesNotContain("_prefix", renamedText, StringComparison.Ordinal);

            // 5. Format document
            var unformatted = "public class Fmt:DnsScript{public override ValueTask Process(DnsContext c,CancellationToken ct=default){return ValueTask.CompletedTask;}}";
            var formatEdits = await session.FormatDocumentAsync(unformatted);
            Assert.NotEmpty(formatEdits);

            // 6. Code fixes (missing abstract member or missing using)
            var incomplete = "public class MissingUsing : DnsScript { public void M() { var sb = new StringBuilder(); } public override ValueTask Process(DnsContext ctx, CancellationToken ct = default) => ValueTask.CompletedTask; }";
            var sbCol = incomplete.IndexOf("StringBuilder", StringComparison.Ordinal) + 2;
            var actions = await session.GetCodeActionsAsync(incomplete, 1, sbCol, 1, sbCol);
            Assert.NotEmpty(actions);
        }

        [Fact]
        public void WebSocketOriginMiddleware_ValidatesSameOriginAndAllowsMissingOrigin()
        {
            static DefaultHttpContext MakeContext(bool https, string host, string? origin)
            {
                var ctx = new DefaultHttpContext();
                ctx.Request.IsHttps = https;
                ctx.Request.Host = new HostString(host);
                if (origin is not null)
                {
                    ctx.Request.Headers.Origin = origin;
                }
                return ctx;
            }

            Assert.True(WebSocketOriginMiddleware.IsOriginAllowed(MakeContext(true, "2.26.76.191", null)));
            Assert.True(WebSocketOriginMiddleware.IsOriginAllowed(MakeContext(true, "2.26.76.191", "https://2.26.76.191")));
            Assert.True(WebSocketOriginMiddleware.IsOriginAllowed(MakeContext(true, "dns.example.com:8443", "https://dns.example.com:8443")));
            Assert.False(WebSocketOriginMiddleware.IsOriginAllowed(MakeContext(true, "2.26.76.191", "http://2.26.76.191")));
            Assert.False(WebSocketOriginMiddleware.IsOriginAllowed(MakeContext(true, "2.26.76.191", "https://evil.example.com")));
            Assert.False(WebSocketOriginMiddleware.IsOriginAllowed(MakeContext(true, "2.26.76.191", "https://2.26.76.191:8081")));
        }

        [Fact]
        public async Task WebSockets_SupportHttp11AndHttp2ExtendedConnect()
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=localhost", ecdsa, HashAlgorithmName.SHA256);
            using var ephemeralCert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            using var cert = X509CertificateLoader.LoadPkcs12(
                ephemeralCert.Export(X509ContentType.Pfx, "test"),
                "test");

            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<ScriptLanguageService>();
            builder.Services.AddSingleton<InMemoryLogStore>();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, 0, listenOptions =>
                {
                    listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                    listenOptions.UseHttps(cert);
                });
            });

            await using var app = builder.Build();
            app.UseRouting();
            app.UseWebSockets();
            app.MapScriptLanguageWebSocket();
            app.MapLogsWebSocket();

            await app.StartAsync();
            try
            {
                var address = app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!
                    .Addresses.Single();
                var baseUri = new Uri(address.Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase));

                using var handler = new SocketsHttpHandler
                {
                    SslOptions =
                    {
                        RemoteCertificateValidationCallback = (_, _, _, _) => true,
                    },
                };
                using var invoker = new HttpMessageInvoker(handler);

                foreach (var version in new[] { HttpVersion.Version11, HttpVersion.Version20 })
                {
                    using var scriptWs = new ClientWebSocket();
                    scriptWs.Options.HttpVersion = version;
                    scriptWs.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
                    await scriptWs.ConnectAsync(new Uri(baseUri, "/api/scripts/ws"), invoker, CancellationToken.None);
                    Assert.Equal(WebSocketState.Open, scriptWs.State);

                    var syncPayload = Encoding.UTF8.GetBytes("""{"id":"1","type":"sync","code":"public class Foo : DnsScript { }"}""");
                    await scriptWs.SendAsync(syncPayload, WebSocketMessageType.Text, true, CancellationToken.None);
                    var recvBuf = new byte[16 * 1024];
                    var recvResult = await scriptWs.ReceiveAsync(recvBuf, CancellationToken.None);
                    var recvJson = Encoding.UTF8.GetString(recvBuf, 0, recvResult.Count);
                    Assert.Contains("\"type\":\"diagnostics\"", recvJson, StringComparison.Ordinal);

                    using var logsWs = new ClientWebSocket();
                    logsWs.Options.HttpVersion = version;
                    logsWs.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
                    await logsWs.ConnectAsync(new Uri(baseUri, "/api/logs/ws"), invoker, CancellationToken.None);
                    Assert.Equal(WebSocketState.Open, logsWs.State);

                    var logsResult = await logsWs.ReceiveAsync(recvBuf, CancellationToken.None);
                    var logsJson = Encoding.UTF8.GetString(recvBuf, 0, logsResult.Count);
                    Assert.Contains("\"type\":\"snapshot\"", logsJson, StringComparison.Ordinal);
                }
            }
            finally
            {
                await app.StopAsync();
            }
        }
    }
}
