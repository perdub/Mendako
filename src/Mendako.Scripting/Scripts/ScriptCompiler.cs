using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Mendako.Utils;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Scripts
{
    public class ScriptCompiler
    {
        public const string GlobalUsings = """
            global using System;
            global using System.Linq;
            global using System.Collections.Generic;
            global using Mendako.Scripts.Interfaces;
            global using Mendako.Scripts.Attributes;
            global using System.Threading;
            global using System.Threading.Tasks;
            global using ARSoft.Tools.Net.Dns;
            global using Mendako.Dns;
            global using ARSoft.Tools.Net;
            global using System.Net;
            global using System.Net.Http;
            global using Microsoft.Extensions.Logging;
            """;

        private readonly ILogger<ScriptCompiler>? _logger;
        private readonly string _assembliesDirectory;
        private readonly ConcurrentDictionary<object, AssemblyLoadContext> _contexts = new();
        private readonly ConcurrentDictionary<object, Assembly> _assemblies = new();
        private readonly ConcurrentDictionary<Guid, object> _scriptLoadKeys = new();

        public ScriptCompiler() : this(null, null)
        {
        }

        [ActivatorUtilitiesConstructor]
        public ScriptCompiler(ILogger<ScriptCompiler>? logger, string? assembliesDirectory = null)
        {
            _logger = logger;
            _assembliesDirectory = string.IsNullOrWhiteSpace(assembliesDirectory)
                ? AppPaths.AssembliesDirectory
                : assembliesDirectory;
        }

        public string ComputeContentHash(string sourceCode)
        {
            var appVersion = typeof(ScriptCompiler).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(ScriptCompiler).Assembly.GetName().Version?.ToString()
                ?? "0.0.0";

            var payload = $"{appVersion}\n{GlobalUsings}\n{sourceCode}";
            var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
            return Convert.ToHexStringLower(hashBytes);
        }

        public object Build(string sourceFile)
        {
            var (key, _, _, _) = CompileOrLoadCached(sourceFile, cacheDirectory: null);
            return key;
        }

        public (object Key, Assembly Assembly, string Hash, bool FromCache) CompileOrLoadCached(
            string sourceCode,
            string? cacheDirectory = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceCode);

            var hash = ComputeContentHash(sourceCode);
            var targetDir = cacheDirectory;
            var nugetCacheDir = string.IsNullOrWhiteSpace(targetDir)
                ? ScriptNuGetResolver.GetDefaultCacheDirectory()
                : Path.Combine(targetDir, "nuget");
            var extraRefs = ScriptNuGetResolver.ResolveAsync(sourceCode, nugetCacheDir, _logger)
                .GetAwaiter()
                .GetResult();

            if (!string.IsNullOrWhiteSpace(targetDir))
            {
                var cachedDll = Path.Combine(targetDir, $"{hash}.dll");
                if (File.Exists(cachedDll))
                {
                    var cachedBytes = File.ReadAllBytes(cachedDll);
                    using var cachedStream = new MemoryStream(cachedBytes);
                    var cachedKey = LoadFromStream(cachedStream, $"mendako.runtime.plugin.{hash[..12]}", extraRefs);
                    return (cachedKey, _assemblies[cachedKey], hash, true);
                }
            }

            var assemblyBytes = CompileWithRoslyn(sourceCode, $"mendako.runtime.plugin.{Guid.NewGuid():N}", extraRefs);
            if (!string.IsNullOrWhiteSpace(targetDir))
            {
                Directory.CreateDirectory(targetDir);
                var cachedDll = Path.Combine(targetDir, $"{hash}.dll");
                var tempPath = Path.Combine(targetDir, $"{hash}.{Guid.NewGuid():N}.tmp");
                File.WriteAllBytes(tempPath, assemblyBytes);
                File.Move(tempPath, cachedDll, overwrite: true);
            }

            using var stream = new MemoryStream(assemblyBytes);
            var key = LoadFromStream(stream, $"mendako.runtime.plugin.{hash[..12]}", extraRefs);
            return (key, _assemblies[key], hash, false);
        }

        public (Assembly Assembly, string Hash, bool FromCache) LoadOrReplaceScript(
            Guid scriptSourceId,
            string sourceCode,
            bool useCache = true)
        {
            UnloadScript(scriptSourceId);

            var (key, assembly, hash, fromCache) = CompileOrLoadCached(
                sourceCode,
                useCache ? _assembliesDirectory : null);

            _scriptLoadKeys[scriptSourceId] = key;
            return (assembly, hash, fromCache);
        }

        public bool UnloadScript(Guid scriptSourceId)
        {
            if (!_scriptLoadKeys.TryRemove(scriptSourceId, out var existingKey))
            {
                return false;
            }

            Unload(existingKey);
            return true;
        }

        public IReadOnlyCollection<Assembly> GetLoadedAssemblies()
        {
            return _assemblies.Values.ToList();
        }

        public async Task LoadAllFromDbAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(serviceProvider);

            var scope = serviceProvider.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppContext>();
                var sources = await db.ScriptSources
                    .Include(s => s.Versions)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var validHashes = await ProcessStartupSourcesAsync(sources).ConfigureAwait(false);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                PruneUnusedCacheFiles(validHashes);
            }
        }

        public Assembly GetAssembly(object key)
        {
            if (_assemblies.TryGetValue(key, out var assembly))
            {
                return assembly;
            }

            throw new KeyNotFoundException("Compiled assembly key was not found.");
        }

        public void Unload(object key)
        {
            _assemblies.TryRemove(key, out _);
            if (_contexts.TryRemove(key, out var context))
            {
                context.Unload();
            }
        }

        private Task<HashSet<string>> ProcessStartupSourcesAsync(List<Source.ScriptSource> sources)
        {
            var validHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var source in sources)
            {
                foreach (var hash in source.Versions.Select(v => v.ContentHash).Where(h => !string.IsNullOrWhiteSpace(h)))
                {
                    validHashes.Add(hash);
                }

                if (!source.Enabled || source.ActiveVersionId is null)
                {
                    UnloadScript(source.Id);
                    continue;
                }

                var activeVersion = source.Versions.FirstOrDefault(v => v.Id == source.ActiveVersionId.Value);
                if (activeVersion is null || string.IsNullOrWhiteSpace(activeVersion.SourceCode))
                {
                    continue;
                }

                try
                {
                    var (_, hash, fromCache) = LoadOrReplaceScript(source.Id, activeVersion.SourceCode, useCache: true);
                    validHashes.Add(hash);
                    source.LastCompileError = null;
                    _logger?.LogInformation(
                        "Loaded script '{ScriptName}' v{Version} ({Mode}).",
                        source.ScriptName,
                        activeVersion.VersionNumber,
                        fromCache ? "cache" : "compiled");
                }
                catch (Exception ex)
                {
                    source.LastCompileError = ex.Message;
                    _logger?.LogError(
                        ex,
                        "Failed to load script '{ScriptName}' v{Version} during startup.",
                        source.ScriptName,
                        activeVersion.VersionNumber);
                }
            }

            return Task.FromResult(validHashes);
        }

        private void PruneUnusedCacheFiles(HashSet<string> validHashes)
        {
            if (!Directory.Exists(_assembliesDirectory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(_assembliesDirectory, "*.dll"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!validHashes.Contains(name))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (IOException ex)
                    {
                        _logger?.LogDebug(ex, "Could not delete unused cached assembly '{File}'.", file);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static byte[] CompileWithRoslyn(
            string sourceCode,
            string assemblyName,
            IReadOnlyList<string>? extraReferencePaths = null)
        {
            // Keep Microsoft.CodeAnalysis in a separate non-inlined assembly/type boundary so startup and cached DLL loads do not load Roslyn.
            return RoslynScriptCompiler.EmitAssemblyBytes(sourceCode, assemblyName, GlobalUsings, extraReferencePaths);
        }

        private object LoadFromStream(
            Stream stream,
            string? contextName = null,
            IReadOnlyList<string>? extraReferencePaths = null)
        {
            var context = new ScriptAssemblyLoadContext(contextName, extraReferencePaths);
            var assembly = context.LoadFromStream(stream);

            var key = new object();
            _contexts.TryAdd(key, context);
            _assemblies.TryAdd(key, assembly);
            return key;
        }

        private sealed class ScriptAssemblyLoadContext : AssemblyLoadContext
        {
            private readonly Dictionary<string, string> _dependencyPaths;

            public ScriptAssemblyLoadContext(string? name, IReadOnlyList<string>? extraReferencePaths)
                : base(name, isCollectible: true)
            {
                _dependencyPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (extraReferencePaths is not null)
                {
                    foreach (var path in extraReferencePaths.Where(File.Exists))
                    {
                        var simpleName = Path.GetFileNameWithoutExtension(path);
                        if (!string.IsNullOrWhiteSpace(simpleName))
                        {
                            _dependencyPaths[simpleName] = Path.GetFullPath(path);
                        }
                    }
                }
            }

            protected override Assembly? Load(AssemblyName assemblyName)
            {
                var name = assemblyName.Name;
                if (string.IsNullOrWhiteSpace(name))
                {
                    return null;
                }

                // Prefer host-loaded assemblies for shared contracts and runtime identity.
                var existing = Default.Assemblies.FirstOrDefault(a =>
                    string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    return existing;
                }

                if (_dependencyPaths.TryGetValue(name, out var dllPath) && File.Exists(dllPath))
                {
                    return LoadFromAssemblyPath(dllPath);
                }

                return null;
            }
        }
    }
}
