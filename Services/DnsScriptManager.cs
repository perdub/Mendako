using Mendako.Scripts.Interfaces;
using Mendako.Utils;

namespace Mendako.Services
{
    public class DnsScriptManager(IServiceProvider provider, ILogger<DnsScriptManager> logger)
    {
        private Dictionary<string, Type> _scripts = new Dictionary<string, Type>();
        public void FindAllPlugins()
        {
            logger.LogInformation("Init plugin finding.");

            var assemblies = AppDomain.CurrentDomain.GetAssemblies();

            var newScriptDictionary = new Dictionary<string, Type>();

            var dnsScriptManagerType = typeof(DnsScriptManager);
            foreach (var assembly in assemblies) {
                logger.LogDebug("Check {0} assembly..", assembly.FullName);

                var targetPlugins = assembly.GetTypes()
                    .Where(a => dnsScriptManagerType.IsAssignableFrom(a))
                    .Where(c=> !c.IsInterface && !c.IsAbstract)
                    .Where(b=>b.FullName is not null)
                    .ToArray();
                logger.LogDebug("Found {0} plugins..", targetPlugins.Length);

                foreach (var type in targetPlugins) {
                    newScriptDictionary.Add(type.FullName!, type);
                }
            }
            logger.LogInformation("Discovered {0} plugins, starting swap...", newScriptDictionary.Count);

            Interlocked.Exchange(ref _scripts, newScriptDictionary);


        }

        public IDnsScript GetScriptInstance(string fullName) {
            if (_scripts.TryGetValue(fullName, out var type))
            {
                return (ActivatorUtilities.CreateInstance(provider, type) as IDnsScript)!;

            }

            throw new PluginNotFoundException($"Excepted {fullName}");
        }

        public IEnumerable<string> GetScripts()
        {
            return _scripts.Keys.AsEnumerable();
        }
    }
}
