using System.Net;
using Mendako.DTOs;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/ip-lookup")]
    public class IpLookupController(IpLookupService ipLookupService) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<IpLookupInfoDto>> Lookup(
            [FromQuery] string? ip,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip.Trim(), out var address))
            {
                return BadRequest(new { error = "A valid IPv4 or IPv6 address is required." });
            }

            var result = await ipLookupService.LookupAsync(address, cancellationToken).ConfigureAwait(false);
            return Ok(result);
        }
    }
}
