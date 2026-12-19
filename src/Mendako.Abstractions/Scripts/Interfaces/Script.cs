using System.Net.Http;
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
        private static readonly Lazy<SocketsHttpHandler> FallbackHttpHandler = new(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        });

        private IScriptGraphLookup? _graphLookup;
        private IHttpClientFactory? _httpClientFactory;
        private IListManager? _listManager;
        private IIpListManager? _ipListManager;
        private IIpIntelService? _ipIntelService;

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

        /// <summary>
        /// Returns an <see cref="HttpClient"/> backed by <see cref="IHttpClientFactory"/> (with pooled connection lifetime rotation)
        /// so scripts can safely create a client per request without socket exhaustion or stale DNS entries.
        /// </summary>
        protected HttpClient GetHttpClient(string? name = null)
        {
            var factory = _httpClientFactory;
            if (factory is not null)
            {
                return string.IsNullOrWhiteSpace(name)
                    ? factory.CreateClient()
                    : factory.CreateClient(name);
            }

            return new HttpClient(FallbackHttpHandler.Value, disposeHandler: false);
        }

        protected IListManager? ListManager => _listManager;

        protected IIpListManager? IpLists => _ipListManager;

        protected IIpIntelService? IpIntel => _ipIntelService;

        internal void AttachGraph(IScriptGraphLookup? graphLookup)
        {
            _graphLookup = graphLookup;
        }

        internal void AttachHttpClientFactory(IHttpClientFactory? httpClientFactory)
        {
            _httpClientFactory = httpClientFactory;
        }

        internal void AttachListManager(IListManager? listManager)
        {
            _listManager = listManager;
        }

        internal void AttachIpListManager(IIpListManager? ipListManager)
        {
            _ipListManager = ipListManager;
        }

        internal void AttachIpIntelService(IIpIntelService? ipIntelService)
        {
            _ipIntelService = ipIntelService;
        }
    }
}
