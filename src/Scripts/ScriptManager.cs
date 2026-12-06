using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Mendako.Utils;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mendako.Scripts
{
    public class ScriptManager<T>(IServiceProvider provider, ILogger<ScriptManager<T>> logger) where T : Interfaces.Script
    {
        private Dictionary<string, Type> _scripts = new Dictionary<string, Type>();

        private readonly JsonSerializerOptions serializerOptions = new JsonSerializerOptions { WriteIndented = false};
        public void FindAllPlugins()
        {
            logger.LogInformation("Init plugin finding.");

            var assemblies = AppDomain.CurrentDomain.GetAssemblies();

            var newScriptDictionary = new Dictionary<string, Type>();

            var dnsScriptManagerType = typeof(T);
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

        public T GetScriptInstance(string fullName) {
            if (_scripts.TryGetValue(fullName, out var type))
            {
                return ((T)ActivatorUtilities.CreateInstance(provider, type))!;

            }

            throw new PluginNotFoundException($"Excepted {fullName}");
        }

        public IEnumerable<string> GetScripts()
        {
            return _scripts.Keys.AsEnumerable();
        }

        public void DeserializeScript(T instance, string value)
        {
            var json = JsonObject.Parse(value).AsObject();

            var type = instance.GetType();
            var fields = getFields(type);

            foreach (var field in fields)
            {
                if (!field.Key.CanWrite)
                {
                    continue;
                }

                var name = field.Key.Name;

                if (json.TryGetPropertyValue(name, out JsonNode? val))
                {
                    var parced = val.Deserialize(field.Key.PropertyType);
                    field.Key.SetValue(instance, parced);
                }
            }
        }
        public string SerializeScript(T instance)
        {
            //its called fields but actually its properties 
            var type = instance.GetType();
            var fields = getFields(type);

            JsonObject serialize = new JsonObject();

            foreach (var field in fields) {
                var name = field.Key.Name;
                
                var value = field.Key.GetValue(instance);

                serialize.Add(name, JsonSerializer.SerializeToNode(value, field.Key.PropertyType, serializerOptions));
            }

            return serialize.ToJsonString(serializerOptions);
        }

        private IEnumerable<KeyValuePair<PropertyInfo, PropertyAttribute>> getFields(Type type)
        {
            return type
                .GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(b => b.GetCustomAttribute<PropertyAttribute>() is not null)
                .Select(c => KeyValuePair.Create(c, c.GetCustomAttribute<PropertyAttribute>()));
        }
    }
}
