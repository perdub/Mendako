using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Microsoft.AspNetCore.Mvc;
using System.Reflection;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class PipelineController(DnsRequestPipeline pipeline) : ControllerBase
    {
        [HttpGet]
        public IActionResult Get()
        {
            var nodes = pipeline.GetNodes().Select(node => new
            {
                id = node.Id,
                name = node.ScriptName(),
                nextId = node.NextId,
                properties = node.GetType()
                    .GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .Select(p => new { Prop = p, Attr = p.GetCustomAttribute<PropertyAttribute>() })
                    .Where(x => x.Attr is not null)
                    .Select(x => new
                    {
                        key = x.Prop.Name,
                        label = x.Attr!.Name ?? x.Prop.Name,
                        description = x.Attr.Description,
                        readOnly = x.Attr.ReadOnly,
                        value = x.Prop.GetValue(node)?.ToString()
                    })
            });

            return Ok(nodes);
        }
    }
}
