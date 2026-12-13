using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Host.Mef;

namespace Mendako.Scripts
{
    /// <summary>
    /// Singleton factory providing in-memory Roslyn analysis sessions for Monaco Editor IntelliSense.
    /// </summary>
    public sealed class ScriptLanguageService
    {
        private readonly Lazy<MefHostServices> _hostServices = new(() =>
            MefHostServices.Create(MefHostServices.DefaultAssemblies));

        private readonly Lazy<IReadOnlyList<MetadataReference>> _references = new(ScriptCompiler.GetMetadataReferences);

        public ScriptLanguageSession CreateSession()
        {
            return new ScriptLanguageSession(_hostServices.Value, _references.Value);
        }
    }
}
