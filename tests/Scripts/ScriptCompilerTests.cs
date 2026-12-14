using System;
using System.Collections.Generic;
using System.Text;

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
    }
}
