using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Formatting;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.QuickInfo;

namespace Mendako.Scripts
{
    /// <summary>
    /// Singleton factory providing in-memory Roslyn analysis sessions, fixers, and refactorings for Monaco Editor.
    /// </summary>
    public sealed class ScriptLanguageService
    {
        private readonly Lazy<MefHostServices> _hostServices = new(() =>
        {
            var assemblies = MefHostServices.DefaultAssemblies
                .Concat(
                [
                    typeof(Workspace).Assembly,
                    typeof(CSharpCompilation).Assembly,
                    typeof(CompletionService).Assembly,
                    typeof(QuickInfoService).Assembly,
                    typeof(CSharpFormattingOptions).Assembly,
                ])
                .Distinct();
            return MefHostServices.Create(assemblies);
        });

        private readonly Lazy<IReadOnlyList<MetadataReference>> _references = new(RoslynScriptCompiler.GetMetadataReferences);
        private readonly Lazy<ProviderCatalog> _providers = new(DiscoverProviders);

        public ScriptLanguageSession CreateSession()
        {
            var catalog = _providers.Value;
            return new ScriptLanguageSession(
                _hostServices.Value,
                _references.Value,
                catalog.CodeFixersByDiagnostic,
                catalog.Refactorings);
        }

        private static ProviderCatalog DiscoverProviders()
        {
            var featureAssemblies = GetFeatureAssemblies();
            var fixersByDiagnostic = new Dictionary<string, List<CodeFixProvider>>(StringComparer.OrdinalIgnoreCase);
            var refactorings = new List<CodeRefactoringProvider>();

            foreach (var assembly in featureAssemblies)
            {
                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types = ex.Types.Where(t => t is not null).ToArray()!;
                }

                foreach (var type in types)
                {
                    if (type.IsAbstract || type.IsInterface)
                    {
                        continue;
                    }

                    if (typeof(CodeFixProvider).IsAssignableFrom(type) && SupportsCSharp<ExportCodeFixProviderAttribute>(type, a => a.Languages))
                    {
                        if (TryCreateInstance<CodeFixProvider>(type) is { } fixer)
                        {
                            foreach (var diagId in fixer.FixableDiagnosticIds)
                            {
                                if (!fixersByDiagnostic.TryGetValue(diagId, out var list))
                                {
                                    list = [];
                                    fixersByDiagnostic[diagId] = list;
                                }
                                list.Add(fixer);
                            }
                        }
                    }
                    else if (typeof(CodeRefactoringProvider).IsAssignableFrom(type) && SupportsCSharp<ExportCodeRefactoringProviderAttribute>(type, a => a.Languages))
                    {
                        if (TryCreateInstance<CodeRefactoringProvider>(type) is { } refactoring)
                        {
                            refactorings.Add(refactoring);
                        }
                    }
                }
            }

            return new ProviderCatalog(
                fixersByDiagnostic.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<CodeFixProvider>)kv.Value, StringComparer.OrdinalIgnoreCase),
                refactorings);
        }

        private static IReadOnlyList<Assembly> GetFeatureAssemblies()
        {
            var names = new[]
            {
                "Microsoft.CodeAnalysis.Features",
                "Microsoft.CodeAnalysis.CSharp.Features",
            };

            var loaded = new List<Assembly>();
            foreach (var name in names)
            {
                try
                {
                    loaded.Add(Assembly.Load(name));
                }
                catch
                {
                    // Skip unavailable optional Roslyn feature assembly.
                }
            }

            return loaded;
        }

        private static bool SupportsCSharp<TAttr>(Type type, Func<TAttr, string[]> getLanguages) where TAttr : Attribute
        {
            return type.GetCustomAttributes<TAttr>(inherit: true)
                .Any(attr => getLanguages(attr).Contains(LanguageNames.CSharp, StringComparer.OrdinalIgnoreCase));
        }

        private static T? TryCreateInstance<T>(Type type) where T : class
        {
            var ctor = type.GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            if (ctor is null)
            {
                return null;
            }

            try
            {
                return Activator.CreateInstance(type, nonPublic: true) as T;
            }
            catch
            {
                return null;
            }
        }

        private sealed record ProviderCatalog(
            IReadOnlyDictionary<string, IReadOnlyList<CodeFixProvider>> CodeFixersByDiagnostic,
            IReadOnlyList<CodeRefactoringProvider> Refactorings);
    }
}
