using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route(".well-known")]
    public class WellKnownController(AcmeService acmeService) : ControllerBase
    {
        [HttpGet("acme-challenge/{token}")]
        public IActionResult GetAcmeChallenge(string token)
        {
            if (acmeService.TryGetHttpChallenge(token, out var keyAuthorization))
            {
                return Content(keyAuthorization, "text/plain");
            }

            return NotFound();
        }
    }
}
