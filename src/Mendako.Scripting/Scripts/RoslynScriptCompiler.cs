using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyModel;

namespace Mendako.Scripts
{
    internal static class RoslynScriptCompiler
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static byte[] EmitAssemblyBytes(string sourceCode, string assemblyName, string globalUsings)
        {
            var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode, new CSharpParseOptions(LanguageVersion.Latest));
            var usings = CSharpSyntaxTree.ParseText(globalUsings, new CSharpParseOptions(LanguageVersion.Latest));
            var references = GetMetadataReferences();

            var compilation = CSharpCompilation.Create(
                assemblyName,
                [syntaxTree, usings],
                references,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    allowUnsafe: false,
                    optimizationLevel: OptimizationLevel.Release));

            using var mem = new MemoryStream();
            var result = compilation.Emit(mem);
            if (!result.Success)
            {
                var errors = result.Diagnostics
                    .Where(x => x.Severity == DiagnosticSeverity.Error)
                    .Select(x => x.ToString());
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            }

            return mem.ToArray();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static IReadOnlyList<MetadataReference> GetMetadataReferences()
        {
            var context = DependencyContext.Default!;
            var comparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

            var paths = new HashSet<string>(comparer);
            foreach (var library in context.CompileLibraries)
            {
                foreach (var path in library.ResolveReferencePaths().Where(File.Exists))
                {
                    paths.Add(Path.GetFullPath(path));
                }
            }

            return paths.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToList();
        }
    }
}
