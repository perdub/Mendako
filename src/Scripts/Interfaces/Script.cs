using Mendako.Models;
using Mendako.Scripts.Attributes;

namespace Mendako.Scripts.Interfaces
{
    public interface IScriptGraphLookup
    {
        IReadOnlyList<TPlugin> GetPlugins<TPlugin>() where TPlugin : class;
    }

    public abstract class Script : Item, IDisposable
    {
        private IScriptGraphLookup? _graphLookup;

        public string? VisibleName { get; internal set; }

        public string? Description { get; internal set; }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
        }

        public virtual ValueTask Init() { return ValueTask.CompletedTask; }

        //todo: cache type
        public virtual string ScriptName()
        {
            return this.GetType().FullName!;
        }

        public IReadOnlyList<TPlugin> GetPlugins<TPlugin>() where TPlugin : class
        {
            return _graphLookup is null ? [] : _graphLookup.GetPlugins<TPlugin>();
        }

        internal void AttachGraph(IScriptGraphLookup? graphLookup)
        {
            _graphLookup = graphLookup;
        }
    }
}
