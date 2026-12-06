using Basic.Reference.Assemblies;
using Mendako.Scripts.Interfaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyModel;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
namespace Mendako.Scripts
{
    //todo: cache assemblies
    public class ScriptCompiler
    {
        private ConcurrentDictionary<object, AssemblyLoadContext> contexts = new();
        private ConcurrentDictionary<object, Assembly> assemblies = new();

        private const string GLOBAL_USINGS = """
            global using System;
            global using System.Linq;
            global using System.Collections.Generic;
            global using Mendako.Scripts.Interfaces;
            global using Mendako.Scripts.Attributes;
            global using System.Threading.Tasks;
            global using Mendako.Scripts.Attributes;
            global using ARSoft.Tools.Net.Dns;
            global using Mendako.Dns;
            """;
        public object Build(string sourceFile)
        {
            var tmpName = $"mendako.runtime.plugin.{Guid.NewGuid()}";


            var syntaxTree = CSharpSyntaxTree.ParseText(sourceFile, new CSharpParseOptions(
                LanguageVersion.Latest));
            var usings = CSharpSyntaxTree.ParseText(GLOBAL_USINGS);

            var references =
                GetReferences();
            

            var compilation = CSharpCompilation.Create(
                tmpName,
                new[] { syntaxTree, usings },
                references,
                new CSharpCompilationOptions (OutputKind.DynamicallyLinkedLibrary,
                    false, optimizationLevel: OptimizationLevel.Release)
                );

            var mem = new MemoryStream();

            var result = compilation.Emit(mem);

            if (!result.Success)
            {
                var errors = result.Diagnostics
                    .Where(x => x.Severity == DiagnosticSeverity.Error)
                    .Select(x => x.ToString());

                throw new InvalidOperationException(
                    string.Join(Environment.NewLine, errors));
            }

            mem.Position = 0;

            return LoadFromStream(mem, tmpName);
        }


        public Assembly GetAssembly(object key)
        {
            if(assemblies.TryGetValue(key, out var assembly))
            {
                return assembly;
            }
            throw new Exception("not found.");
        }

        public void Unload(object key)
        {
            assemblies.Remove(key, out var assembly);
            contexts.Remove(key, out var context);

            context.Unload();
        }
        private object LoadFromStream(Stream s, string? contextName = null)
        {
            var context = new AssemblyLoadContext(contextName, true);
            var assembly = context.LoadFromStream(s);

            var key = new object();
            contexts.TryAdd(key, context);
            assemblies.TryAdd(key, assembly);

            return key;

        }

        private static IEnumerable<MetadataReference> GetReferences()
        {
            var context = DependencyContext.Default!;

            var comparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

            var paths = new HashSet<string>(comparer);

            foreach (var library in context.CompileLibraries)
            {
                foreach (var path in library.ResolveReferencePaths())
                {
                    if (File.Exists(path))
                        paths.Add(Path.GetFullPath(path));
                }
            }

            return paths.Select(
                path => MetadataReference.CreateFromFile(path)
            );
        }
    }
}
