using Mendako.Scripts;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;
using Microsoft.AspNetCore.Mvc;
using System.Reflection;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class PipelineController(GraphManager<DnsScript> graphManager) : ControllerBase
    {
        [HttpGet]
        public IActionResult Get()
        {
            var currentGraph = graphManager.CurrentGraph;
            var nodes = currentGraph.GetAllNodes().Select(node =>
            {
                var scriptProperties = ScriptManager<DnsScript>.GetScriptProperties(node.GetType())
                    .Select(prop => new
                    {
                        Prop = prop,
                        Attr = prop.GetCustomAttribute<PropertyAttribute>()!
                    })
                    .ToList();

                return new
                {
                    id = node.Id,
                    name = node.ScriptName(),
                    isEnter = ReferenceEquals(node, currentGraph.Enter),
                    nextId = node.NextId,
                    properties = scriptProperties.Select(x => new
                    {
                        key = x.Prop.Name,
                        label = x.Attr.Name ?? x.Prop.Name,
                        description = x.Attr.Description,
                        readOnly = x.Attr.ReadOnly,
                        value = ScriptManager<DnsScript>.IsScriptLinkProperty(x.Prop)
                            ? (x.Prop.GetValue(node) as Script)?.Id.ToString()
                            : x.Prop.GetValue(node)?.ToString()
                    }),
                    links = scriptProperties
                        .Where(x => ScriptManager<DnsScript>.IsScriptLinkProperty(x.Prop))
                        .Select(x => new
                        {
                            key = x.Prop.Name,
                            label = x.Attr.Name ?? x.Prop.Name,
                            targetId = (x.Prop.GetValue(node) as Script)?.Id
                        })
                };
            });

            return Ok(nodes);
        }
    }
}
