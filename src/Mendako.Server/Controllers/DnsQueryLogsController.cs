using Mendako.DTOs;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/dns-logs")]
    public class DnsQueryLogsController(DnsQueryLogStore queryLogStore) : ControllerBase
    {
        [HttpGet]
        public ActionResult<DnsQueryLogsResponseDto> Get(
            [FromQuery] int limit = 500,
            [FromQuery] string? status = null,
            [FromQuery] string? protocol = null,
            [FromQuery] string? search = null,
            [FromQuery] long? afterId = null)
        {
            return Ok(queryLogStore.Query(limit, status, protocol, search, afterId));
        }

        [HttpPost("clear")]
        public IActionResult Clear()
        {
            queryLogStore.Clear();
            return NoContent();
        }
    }
}
