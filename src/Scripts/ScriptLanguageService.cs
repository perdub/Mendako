using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Formatting;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.QuickInfo;

namespace Mendako.Scripts
{
    /// <summary>
    /// Singleton factory providing in-memory Roslyn analysis sessions for Monaco Editor IntelliSense.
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

        private readonly Lazy<IReadOnlyList<MetadataReference>> _references = new(ScriptCompiler.GetMetadataReferences);

        public ScriptLanguageSession CreateSession()
        {
            return new ScriptLanguageSession(_hostServices.Value, _references.Value);
        }
    }
}
