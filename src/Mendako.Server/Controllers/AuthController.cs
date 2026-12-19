using Mendako.DTOs;
using Mendako.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/auth")]
    public class AuthController(AuthService authService, Mendako.Repositories.SettingsRepository settingsRepository) : ControllerBase
    {
        [HttpGet("frontend-settings")]
        public async Task<ActionResult<object>> GetPublicFrontendSettings(CancellationToken cancellationToken)
        {
            var frontSettingsJson = await settingsRepository.Read("front_settings").ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(frontSettingsJson))
            {
                return Ok(new { frontSettings = frontSettingsJson });
            }

            var accentTheme = await settingsRepository.Read("ui_accent_theme").ConfigureAwait(false);
            var customAccentColor = await settingsRepository.Read("ui_accent_custom").ConfigureAwait(false);
            return Ok(new
            {
                frontSettings = (string?)null,
                accentTheme,
                customAccentColor,
            });
        }

        [HttpGet("status")]
        public async Task<ActionResult<AuthStatusDto>> GetStatus(CancellationToken cancellationToken)
        {
            if (!authService.IsConfigured)
            {
                await authService.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }

            var configured = authService.IsConfigured;
            var authenticated = configured
                && authService.ValidateSessionToken(Request.Cookies[AuthService.SessionCookieName]);

            return Ok(new AuthStatusDto(configured, authenticated));
        }

        [HttpPost("setup")]
        public async Task<ActionResult<AuthStatusDto>> Setup(
            [FromBody] SetupPasswordRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var token = await authService.SetupPasswordAsync(request.Password, cancellationToken).ConfigureAwait(false);
                AppendSessionCookie(token);
                return Ok(new AuthStatusDto(Configured: true, Authenticated: true));
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { error = ex.Message });
            }
        }

        [HttpPost("login")]
        public async Task<ActionResult<AuthStatusDto>> Login(
            [FromBody] LoginRequest request,
            CancellationToken cancellationToken)
        {
            if (!authService.IsConfigured)
            {
                await authService.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!authService.IsConfigured)
            {
                return Conflict(new { error = "Administrator password has not been set up yet." });
            }

            var token = await authService.LoginAsync(request.Password, cancellationToken).ConfigureAwait(false);
            if (token is null)
            {
                return Unauthorized(new { error = "Invalid password." });
            }

            AppendSessionCookie(token);
            return Ok(new AuthStatusDto(Configured: true, Authenticated: true));
        }

        [HttpPost("logout")]
        public IActionResult Logout()
        {
            Response.Cookies.Delete(AuthService.SessionCookieName, BuildCookieOptions(isDelete: true));
            return Ok(new AuthStatusDto(authService.IsConfigured, Authenticated: false));
        }

        [HttpPost("change-password")]
        public async Task<ActionResult<AuthStatusDto>> ChangePassword(
            [FromBody] ChangePasswordRequest request,
            CancellationToken cancellationToken)
        {
            if (!authService.ValidateSessionToken(Request.Cookies[AuthService.SessionCookieName]))
            {
                return Unauthorized(new { error = "Unauthorized." });
            }

            try
            {
                var token = await authService.ChangePasswordAsync(
                    request.CurrentPassword,
                    request.NewPassword,
                    cancellationToken).ConfigureAwait(false);
                AppendSessionCookie(token);
                return Ok(new AuthStatusDto(Configured: true, Authenticated: true));
            }
            catch (UnauthorizedAccessException ex)
            {
                return Unauthorized(new { error = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
        }

        private void AppendSessionCookie(string token)
        {
            Response.Cookies.Append(AuthService.SessionCookieName, token, BuildCookieOptions(isDelete: false));
        }

        private CookieOptions BuildCookieOptions(bool isDelete)
        {
            return new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = Request.IsHttps,
                Path = "/",
                Expires = isDelete ? DateTimeOffset.UnixEpoch : DateTimeOffset.UtcNow.AddDays(14),
            };
        }
    }
}
