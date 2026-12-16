using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace tests.Scripts
{
    public class ScriptCompiler
    {
        [Fact]
        public void BaseCompilation()
        {
            var compiler = new Mendako.Scripts.ScriptCompiler();

            var obj = compiler.Build("""
                using System;                
                internal class CompileScript : DnsScript
                {
                    [Property(Name = "Моё тестовое поле. дваб")]
                    public int Blabe { get; set; } = 676767;
                    public override ValueTask Init()
                    {
                        throw new NotImplementedException();
                    }

                    public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
                    {
                        throw new NotImplementedException();
                    }
                }
                """);

            var type = compiler.GetAssembly(obj).GetTypes().Where(a=>a.Name=="CompileScript").First();
            var instance = Activator.CreateInstance(type);
            var value = (int)type.GetProperty("Blabe").GetValue(instance);

            compiler.Unload(obj);

            Assert.Equal(676767, value);
        }

        [Fact]
        public async Task CompileALotOfScripts()
        {
            var tasks = Enumerable.Range(1, 100)
                .Select(a => Task.Run(BaseCompilation));

            await Task.WhenAll(tasks);
        }

        [Fact]
        public void CompiledScriptCanInjectHttpClientFactoryAndHttpClient()
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddHttpClient();
            services.ConfigureHttpClientDefaults(http =>
            {
                http.ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                });
            });
            using var provider = services.BuildServiceProvider();

            var compiler = new Mendako.Scripts.ScriptCompiler();
            var obj = compiler.Build("""
                internal class HttpAwareScript(IHttpClientFactory factory, HttpClient client) : DnsScript
                {
                    public HttpClient ExposeHelperClient() => GetHttpClient();

                    public override ValueTask Process(DnsContext ctx, CancellationToken ct = default)
                    {
                        using var perReq = GetHttpClient();
                        using var viaFactory = factory.CreateClient();
                        return ValueTask.CompletedTask;
                    }
                }
                """);

            var type = compiler.GetAssembly(obj).GetTypes().First(t => t.Name == "HttpAwareScript");
            var instance = (Mendako.Scripts.Interfaces.DnsScript)Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance(provider, type);
            Assert.NotNull(instance);

            using var helperClient = (HttpClient)type.GetMethod("ExposeHelperClient")!.Invoke(instance, null)!;
            Assert.NotNull(helperClient);

            compiler.Unload(obj);
        }
    }
}
