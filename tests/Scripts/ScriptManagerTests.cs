using Mendako.Dns;
using Mendako.Scripts;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Mendako.Utils;
using Microsoft.Extensions.DependencyInjection;
using Org.BouncyCastle.Asn1.X509;
using System;
using System.Collections.Generic;
using System.Text;
using Xunit.Abstractions;

namespace tests.Scripts
{
    public class ScriptManagerTests(ITestOutputHelper  helper)
    {
        [Fact]
        public void TrySerializationAndDeserialization()
        {
            var service = new ServiceCollection();

            service.AddLogging();
            service.AddSingleton<Mendako.Scripts.ScriptManager<DnsScript>>();

            using var provider = service.BuildServiceProvider();

            var manager = provider.GetRequiredService<ScriptManager<DnsScript>>();


            manager.FindAllPlugins();

            var scripts  = manager.GetScripts();

            

            foreach (var script in scripts) {

                helper.WriteLine($"script full name: {script}");
                var instance = manager.GetScriptInstance(script);

                if (instance is not TestScript test)
                    continue;
                else
                    test.Bla = "niii";

                var str = manager.SerializeScript(instance);

                helper.WriteLine(str);

                var second = manager.GetScriptInstance(script);

                manager.DeserializeScript(second, str);



                Assert.Equal(test.Bla, ((TestScript)second).Bla);
            
            }
        }
    }

    internal class TestScript : DnsScript
    {
        [Property(Name = "Моё тестовое поле.")]
        public string Bla { get; set; } = "f";

        [Property(Name = "Моё тестовое поле.")]
        public int Blabe { get; set; } = 67;
        public override ValueTask Init()
        {
            throw new NotImplementedException();
        }

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            throw new NotImplementedException();
        }
    }
}
