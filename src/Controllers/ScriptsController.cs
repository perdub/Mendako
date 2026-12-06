using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class ScriptsController(ScriptCompiler compiler, ScriptManager<DnsScript> scriptManager) : ControllerBase
    {
        public sealed record CompileScriptRequest(string Code);

        [HttpGet]
        public IActionResult Get()
        {
            var scripts = scriptManager.GetScripts().OrderBy(s => s, StringComparer.Ordinal).ToList();
            return Ok(scripts);
        }

        [HttpPost("compile")]
        public IActionResult Compile([FromBody] CompileScriptRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Code))
            {
                return BadRequest(new { success = false, error = "Script source cannot be empty." });
            }

            try
            {
                var key = compiler.Build(request.Code);
                var assembly = compiler.GetAssembly(key);
                var compiledTypes = assembly.GetTypes()
                    .Where(t => typeof(DnsScript).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface)
                    .Select(t => t.FullName ?? t.Name)
                    .ToList();

                scriptManager.FindAllPlugins();

                return Ok(new
                {
                    success = true,
                    compiledTypes
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new
                {
                    success = false,
                    error = ex.Message
                });
            }
        }
    }
}
