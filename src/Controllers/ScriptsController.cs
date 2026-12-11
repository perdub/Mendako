using Mendako.DTOs;
using Mendako.Scripts;
using Mendako.Scripts.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/scripts")]
    public class ScriptsController(ScriptCompiler compiler, ScriptManager<DnsScript> scriptManager) : ControllerBase
    {
        [HttpGet]
        public ActionResult<IReadOnlyList<string>> Get()
        {
            var scripts = scriptManager.GetScripts().OrderBy(s => s, StringComparer.Ordinal).ToList();
            return Ok(scripts);
        }

        [HttpGet("catalog")]
        public ActionResult<IReadOnlyList<ScriptDescriptorDto>> GetCatalog()
        {
            return Ok(PipelineGraphMapper.GetCatalog(scriptManager));
        }

        [HttpPost("compile")]
        public ActionResult<CompileScriptResponse> Compile([FromBody] CompileScriptRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Code))
            {
                return BadRequest(new CompileScriptResponse(false, Error: "Script source cannot be empty."));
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

                return Ok(new CompileScriptResponse(true, CompiledTypes: compiledTypes));
            }
            catch (Exception ex)
            {
                return BadRequest(new CompileScriptResponse(false, Error: ex.Message));
            }
        }
    }
}
