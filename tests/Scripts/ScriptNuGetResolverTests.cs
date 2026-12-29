using Mendako.Scripts;

namespace tests.Scripts
{
    public class ScriptNuGetResolverTests
    {
        [Fact]
        public void ParseDirectives_ParsesVersionedUnversionedAndDeduplicates()
        {
            const string source = """
                #r "nuget: Newtonsoft.Json, 13.0.3"
                #r "nuget: Humanizer.Core"
                #r "nuget: Newtonsoft.Json, 12.0.1"
                // #r "nuget: Ignored.Comment, 1.0.0"
                #r "nuget: Wild.Pkg, *"
                public class Demo {}
                """;

            var refs = ScriptNuGetResolver.ParseDirectives(source);

            Assert.Equal(3, refs.Count);
            Assert.Equal("Newtonsoft.Json", refs[0].Id);
            Assert.Equal("13.0.3", refs[0].Version);
            Assert.Equal("Humanizer.Core", refs[1].Id);
            Assert.Null(refs[1].Version);
            Assert.Equal("Wild.Pkg", refs[2].Id);
            Assert.Null(refs[2].Version);
        }

        [Fact]
        public void StripDirectives_ReplacesWithBlankLinesPreservingLineCount()
        {
            const string source = "#r \"nuget: Newtonsoft.Json, 13.0.3\"\nusing System;\npublic class Demo {}";
            var stripped = ScriptNuGetResolver.StripDirectives(source);

            var origLines = source.Split('\n');
            var strippedLines = stripped.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

            Assert.Equal(origLines.Length, strippedLines.Length);
            Assert.Equal(string.Empty, strippedLines[0]);
            Assert.Equal("using System;", strippedLines[1]);
        }

        [Fact]
        public void SelectBestLibDlls_PrefersNewestCompatibleTfm()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"mendako-nuget-test-{Guid.NewGuid():N}");
            try
            {
                var ns20 = Path.Combine(tempDir, "lib", "netstandard2.0");
                var net80 = Path.Combine(tempDir, "lib", "net8.0");
                Directory.CreateDirectory(ns20);
                Directory.CreateDirectory(net80);
                File.WriteAllText(Path.Combine(ns20, "Pkg.dll"), "ns20");
                File.WriteAllText(Path.Combine(net80, "Pkg.dll"), "net80");

                var selected = ScriptNuGetResolver.SelectBestLibDlls(tempDir);
                Assert.Single(selected);
                Assert.EndsWith(Path.Combine("net8.0", "Pkg.dll"), selected[0], StringComparison.Ordinal);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }
    }
}
