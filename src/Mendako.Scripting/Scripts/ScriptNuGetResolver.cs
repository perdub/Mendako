using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mendako.Utils;

namespace Mendako.Scripts
{
    public sealed record NuGetPackageRef(string Id, string? Version);

    /// <summary>
    /// Parses `#r "nuget: PackageId[, Version]"` directives from C# script source,
    /// downloads packages from NuGet v3 flat-container API into a local disk cache,
    /// selects the best matching lib/&lt;tfm&gt;/*.dll assets, and resolves transitive dependencies.
    /// </summary>
    public static partial class ScriptNuGetResolver
    {
        private const string FlatContainerBase = "https://api.nuget.org/v3-flatcontainer";
        private static readonly HttpClient Http = new()
        {
            Timeout = TimeSpan.FromSeconds(45),
        };

        private static readonly string[] PreferredTfms =
        [
            "net11.0",
            "net10.0",
            "net9.0",
            "net8.0",
            "net7.0",
            "net6.0",
            "net5.0",
            "netcoreapp3.1",
            "netstandard2.1",
            "netstandard2.0",
            "netstandard1.6",
            "netstandard1.5",
            "netstandard1.4",
            "netstandard1.3",
            "netstandard1.2",
            "netstandard1.1",
            "netstandard1.0",
        ];

        // Matches lines like: #r "nuget: Newtonsoft.Json, 13.0.3" or #r "nuget: Humanizer.Core"
        [GeneratedRegex(@"^\s*#r\s+""nuget:\s*([A-Za-z0-9._-]+)(?:\s*,\s*([^""\s]+))?\s*""\s*;?\s*$", RegexOptions.Compiled)]
        private static partial Regex NuGetDirectiveRegex();

        public static IReadOnlyList<NuGetPackageRef> ParseDirectives(string sourceCode)
        {
            if (string.IsNullOrWhiteSpace(sourceCode))
            {
                return [];
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<NuGetPackageRef>();

            using var reader = new StringReader(sourceCode);
            while (reader.ReadLine() is { } line)
            {
                var match = NuGetDirectiveRegex().Match(line);
                if (!match.Success)
                {
                    continue;
                }

                var id = match.Groups[1].Value.Trim();
                var version = match.Groups[2].Success ? match.Groups[2].Value.Trim() : null;
                if (string.IsNullOrEmpty(version) || version == "*")
                {
                    version = null;
                }

                if (seen.Add(id))
                {
                    list.Add(new NuGetPackageRef(id, version));
                }
            }

            return list;
        }

        /// <summary>
        /// Replaces `#r "nuget: ..."` directive lines with empty lines so Roslyn line numbers stay accurate.
        /// </summary>
        public static string StripDirectives(string sourceCode)
        {
            if (string.IsNullOrWhiteSpace(sourceCode) || !sourceCode.Contains("#r", StringComparison.Ordinal))
            {
                return sourceCode;
            }

            var lines = sourceCode.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (NuGetDirectiveRegex().IsMatch(lines[i]))
                {
                    lines[i] = string.Empty;
                }
            }

            return string.Join(Environment.NewLine, lines);
        }

        public static string GetDefaultCacheDirectory()
        {
            return Path.Combine(AppPaths.AssembliesDirectory, "nuget");
        }

        public static async Task<IReadOnlyList<string>> ResolveAsync(
            string sourceCode,
            string? cacheDirectory = null,
            ILogger? logger = null,
            CancellationToken cancellationToken = default)
        {
            var directives = ParseDirectives(sourceCode);
            if (directives.Count == 0)
            {
                return [];
            }

            var rootCache = string.IsNullOrWhiteSpace(cacheDirectory)
                ? GetDefaultCacheDirectory()
                : cacheDirectory;
            Directory.CreateDirectory(rootCache);

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dllPaths = new HashSet<string>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var queue = new Queue<(NuGetPackageRef Ref, int Depth)>();

            foreach (var d in directives)
            {
                queue.Enqueue((d, 0));
            }

            const int maxDepth = 6;
            while (queue.Count > 0)
            {
                var (pkg, depth) = queue.Dequeue();
                if (depth > maxDepth || !visited.Add(pkg.Id))
                {
                    continue;
                }

                // Skip packages already loaded by the host runtime when no explicit version override is needed.
                if (IsProvidedByHost(pkg.Id))
                {
                    continue;
                }

                var version = pkg.Version ?? await ResolveLatestStableVersionAsync(pkg.Id, cancellationToken).ConfigureAwait(false);
                var pkgDir = Path.Combine(rootCache, pkg.Id.ToLowerInvariant(), version.ToLowerInvariant());
                var markerFile = Path.Combine(pkgDir, ".extracted");

                if (!File.Exists(markerFile))
                {
                    await DownloadAndExtractAsync(pkg.Id, version, pkgDir, logger, cancellationToken).ConfigureAwait(false);
                    await File.WriteAllTextAsync(markerFile, version, cancellationToken).ConfigureAwait(false);
                }

                foreach (var dll in SelectBestLibDlls(pkgDir))
                {
                    dllPaths.Add(Path.GetFullPath(dll));
                }

                foreach (var dep in ReadNuspecDependencies(pkgDir))
                {
                    if (!visited.Contains(dep.Id) && !IsProvidedByHost(dep.Id))
                    {
                        queue.Enqueue((dep, depth + 1));
                    }
                }
            }

            return dllPaths.ToList();
        }

        public static IReadOnlyList<string> SelectBestLibDlls(string packageDir)
        {
            var libDir = Path.Combine(packageDir, "lib");
            if (!Directory.Exists(libDir))
            {
                return [];
            }

            var tfmDirs = Directory.GetDirectories(libDir)
                .Select(d => (Dir: d, Name: Path.GetFileName(d).ToLowerInvariant()))
                .ToList();

            foreach (var preferred in PreferredTfms)
            {
                var match = tfmDirs.FirstOrDefault(t => string.Equals(t.Name, preferred, StringComparison.OrdinalIgnoreCase));
                if (match.Dir is not null)
                {
                    var dlls = Directory.GetFiles(match.Dir, "*.dll", SearchOption.TopDirectoryOnly);
                    if (dlls.Length > 0)
                    {
                        return dlls;
                    }
                }
            }

            return [];
        }

        private static bool IsProvidedByHost(string packageId)
        {
            // Never download runtime-provided assemblies that would conflict with host ALC identity.
            if (packageId.Equals("Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase)
                || packageId.Equals("Microsoft.AspNetCore.App", StringComparison.OrdinalIgnoreCase)
                || packageId.Equals("NETStandard.Library", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var loaded = AppDomain.CurrentDomain.GetAssemblies();
            return loaded.Any(a => string.Equals(a.GetName().Name, packageId, StringComparison.OrdinalIgnoreCase));
        }

        private static async Task<string> ResolveLatestStableVersionAsync(string packageId, CancellationToken cancellationToken)
        {
            var idLower = packageId.ToLowerInvariant();
            var url = $"{FlatContainerBase}/{idLower}/index.json";
            using var resp = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"Failed to query NuGet versions for '{packageId}' (HTTP {(int)resp.StatusCode}).");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("versions", out var versionsProp) || versionsProp.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"NuGet index.json for '{packageId}' did not contain a versions array.");
            }

            string? latestStable = null;
            string? latestAny = null;
            foreach (var v in versionsProp.EnumerateArray())
            {
                var str = v.GetString();
                if (string.IsNullOrWhiteSpace(str))
                {
                    continue;
                }

                latestAny = str;
                if (!str.Contains('-', StringComparison.Ordinal))
                {
                    latestStable = str;
                }
            }

            return latestStable ?? latestAny
                ?? throw new InvalidOperationException($"No versions found on NuGet for package '{packageId}'.");
        }

        private static async Task DownloadAndExtractAsync(
            string packageId,
            string version,
            string destDir,
            ILogger? logger,
            CancellationToken cancellationToken)
        {
            var idLower = packageId.ToLowerInvariant();
            var verLower = version.ToLowerInvariant();
            var url = $"{FlatContainerBase}/{idLower}/{verLower}/{idLower}.{verLower}.nupkg";

            logger?.LogInformation("Downloading NuGet package {PackageId} {Version} for C# script...", packageId, version);

            using var resp = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Failed to download NuGet package '{packageId}' version '{version}' (HTTP {(int)resp.StatusCode}).");
            }

            var tempDir = destDir + ".tmp-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(tempDir);
            try
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        continue;
                    }

                    // Only extract lib/ assemblies and the root .nuspec manifest.
                    var normalized = entry.FullName.Replace('\\', '/');
                    var isLibDll = normalized.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
                        && normalized.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                    var isNuspec = !normalized.Contains('/', StringComparison.Ordinal)
                        && normalized.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase);

                    if (!isLibDll && !isNuspec)
                    {
                        continue;
                    }

                    var targetPath = Path.GetFullPath(Path.Combine(tempDir, normalized));
                    var tempRoot = Path.GetFullPath(tempDir) + Path.DirectorySeparatorChar;
                    if (!targetPath.StartsWith(tempRoot, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    entry.ExtractToFile(targetPath, overwrite: true);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destDir)!);
                if (Directory.Exists(destDir))
                {
                    Directory.Delete(destDir, recursive: true);
                }

                Directory.Move(tempDir, destDir);
            }
            catch
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                throw;
            }
        }

        private static IReadOnlyList<NuGetPackageRef> ReadNuspecDependencies(string packageDir)
        {
            var nuspec = Directory.GetFiles(packageDir, "*.nuspec", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (nuspec is null)
            {
                return [];
            }

            try
            {
                var doc = XDocument.Load(nuspec);
                var depsElement = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "dependencies");
                if (depsElement is null)
                {
                    return [];
                }

                var groups = depsElement.Elements().Where(e => e.Name.LocalName == "group").ToList();
                XElement? chosenGroup = null;

                if (groups.Count > 0)
                {
                    foreach (var preferred in PreferredTfms)
                    {
                        var normPref = NormalizeTfm(preferred);
                        chosenGroup = groups.FirstOrDefault(g =>
                            string.Equals(NormalizeTfm(g.Attribute("targetFramework")?.Value), normPref, StringComparison.OrdinalIgnoreCase));
                        if (chosenGroup is not null)
                        {
                            break;
                        }
                    }

                    chosenGroup ??= groups.FirstOrDefault(g => string.IsNullOrWhiteSpace(g.Attribute("targetFramework")?.Value));
                }

                var source = chosenGroup ?? depsElement;
                var result = new List<NuGetPackageRef>();
                foreach (var dep in source.Elements().Where(e => e.Name.LocalName == "dependency"))
                {
                    var id = dep.Attribute("id")?.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    var rawVer = dep.Attribute("version")?.Value?.Trim();
                    string? ver = null;
                    if (!string.IsNullOrWhiteSpace(rawVer))
                    {
                        // Strip NuGet version range brackets, e.g. "[1.2.3, )" -> "1.2.3"
                        var cleaned = rawVer.Trim('[', ']', '(', ')').Split(',')[0].Trim();
                        if (!string.IsNullOrWhiteSpace(cleaned))
                        {
                            ver = cleaned;
                        }
                    }

                    result.Add(new NuGetPackageRef(id, ver));
                }

                return result;
            }
            catch
            {
                return [];
            }
        }

        private static string NormalizeTfm(string? tfm)
        {
            if (string.IsNullOrWhiteSpace(tfm))
            {
                return string.Empty;
            }

            return tfm.Trim().ToLowerInvariant()
                .Replace(".netstandard", "netstandard", StringComparison.Ordinal)
                .Replace(".netcoreapp", "netcoreapp", StringComparison.Ordinal)
                .Replace("net", "net", StringComparison.Ordinal);
        }
    }
}
