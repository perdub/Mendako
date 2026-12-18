using Mendako.DTOs;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/logs")]
    public class LogsController(InMemoryLogStore logStore) : ControllerBase
    {
        [HttpGet]
        public ActionResult<LogsResponseDto> Get(
            [FromQuery] int limit = 500,
            [FromQuery] LogLevel? level = null,
            [FromQuery] string? search = null,
            [FromQuery] long? afterId = null)
        {
            return Ok(logStore.Query(limit, level, search, afterId));
        }

        [HttpPost("clear")]
        public IActionResult Clear()
        {
            logStore.Clear();
            return NoContent();
        }
    }
}
