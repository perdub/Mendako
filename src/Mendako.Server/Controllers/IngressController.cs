using Mendako.DTOs;
using Mendako.Models;
using Mendako.Repositories;
using Mendako.Services;
using Mendako.Services.Ingress;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Controllers
{
    [ApiController]
    [Route("api/ingress")]
    public class IngressController(
        IngressRepository repository,
        ProxyEdgeHostedService edgeService,
        AppContext dbContext) : ControllerBase
    {
        private ObjectResult ReloadFailure() => StatusCode(503, new ApiErrorDto(
            "Ingress could not apply the stored configuration. Check ingress status and logs before retrying."));

        [HttpGet("status")]
        public ActionResult<IngressStatusDto> GetStatus()
        {
            return Ok(edgeService.GetStatusSnapshot());
        }

        [HttpPost("reload")]
        public async Task<ActionResult<IngressStatusDto>> Reload(CancellationToken cancellationToken)
        {
            if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                return ReloadFailure();
            return Ok(edgeService.GetStatusSnapshot());
        }

        [HttpGet("settings")]
        public async Task<ActionResult<IngressSettingsDto>> GetSettings(CancellationToken cancellationToken)
        {
            var settings = await repository.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            return Ok(settings);
        }

        [HttpPut("settings")]
        public async Task<ActionResult<IngressSettingsDto>> UpdateSettings(
            [FromBody] UpdateIngressSettingsRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var updated = await repository.UpdateSettingsAsync(request, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return Ok(updated);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpGet("routes")]
        public async Task<ActionResult<IReadOnlyList<SniRouteDto>>> GetRoutes(CancellationToken cancellationToken)
        {
            var routes = await repository.GetRoutesAsync(cancellationToken).ConfigureAwait(false);
            var listNames = await dbContext.DomainLists
                .AsNoTracking()
                .ToDictionaryAsync(l => l.Id, l => l.Name, cancellationToken)
                .ConfigureAwait(false);
            return Ok(routes.Select(r => ToRouteDto(r, listNames)).ToList());
        }

        [HttpPost("routes")]
        public async Task<ActionResult<SniRouteDto>> CreateRoute(
            [FromBody] UpsertSniRouteRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var created = await repository.CreateRouteAsync(request, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                var listName = created.DomainListId.HasValue
                    ? await dbContext.DomainLists.AsNoTracking()
                        .Where(l => l.Id == created.DomainListId.Value)
                        .Select(l => l.Name)
                        .FirstOrDefaultAsync(cancellationToken)
                        .ConfigureAwait(false)
                    : null;
                return Ok(ToRouteDto(created, listName));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPut("routes/{routeId:guid}")]
        public async Task<ActionResult<SniRouteDto>> UpdateRoute(
            Guid routeId,
            [FromBody] UpsertSniRouteRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var updated = await repository.UpdateRouteAsync(routeId, request, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                var listName = updated.DomainListId.HasValue
                    ? await dbContext.DomainLists.AsNoTracking()
                        .Where(l => l.Id == updated.DomainListId.Value)
                        .Select(l => l.Name)
                        .FirstOrDefaultAsync(cancellationToken)
                        .ConfigureAwait(false)
                    : null;
                return Ok(ToRouteDto(updated, listName));
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpDelete("routes/{routeId:guid}")]
        public async Task<ActionResult> DeleteRoute(Guid routeId, CancellationToken cancellationToken)
        {
            try
            {
                await repository.DeleteRouteAsync(routeId, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return NoContent();
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
        }

        [HttpGet("tunnels")]
        public async Task<ActionResult<IReadOnlyList<NetworkTunnelDto>>> GetTunnels(CancellationToken cancellationToken)
        {
            var tunnels = await repository.GetTunnelsAsync(cancellationToken).ConfigureAwait(false);
            return Ok(tunnels.Select(ToTunnelDto).ToList());
        }

        [HttpPost("tunnels")]
        public async Task<ActionResult<NetworkTunnelDto>> CreateTunnel(
            [FromBody] UpsertNetworkTunnelRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var created = await repository.CreateTunnelAsync(request, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return Ok(ToTunnelDto(created));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPut("tunnels/{tunnelId:guid}")]
        public async Task<ActionResult<NetworkTunnelDto>> UpdateTunnel(
            Guid tunnelId,
            [FromBody] UpsertNetworkTunnelRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var updated = await repository.UpdateTunnelAsync(tunnelId, request, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return Ok(ToTunnelDto(updated));
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpDelete("tunnels/{tunnelId:guid}")]
        public async Task<ActionResult> DeleteTunnel(Guid tunnelId, CancellationToken cancellationToken)
        {
            try
            {
                await repository.DeleteTunnelAsync(tunnelId, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return NoContent();
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
        }

        [HttpGet("ca")]
        public async Task<ActionResult<IngressCaInfoDto>> GetCaInfo(CancellationToken cancellationToken)
        {
            var info = await repository.GetCaInfoAsync(cancellationToken).ConfigureAwait(false);
            return Ok(info);
        }

        [HttpPost("ca/reissue")]
        public async Task<ActionResult<IngressCaInfoDto>> ReissueCa(
            [FromBody] ReissueIngressCaRequest? request,
            CancellationToken cancellationToken)
        {
            try
            {
                var info = await repository.ReissueCaAsync(
                    request?.Algorithm,
                    request?.CommonName,
                    request?.ValidityDays ?? 3650,
                    cancellationToken).ConfigureAwait(false);
                edgeService.ClearCertCache();
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return Ok(info);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpGet("ca/cert")]
        public async Task<IActionResult> DownloadCaCert(CancellationToken cancellationToken)
        {
            var pair = await repository.GetCaPemPairAsync(cancellationToken).ConfigureAwait(false);
            if (pair is null)
            {
                return NotFound(new ApiErrorDto("MITM Intermediate CA certificate has not been generated yet."));
            }

            var bytes = System.Text.Encoding.UTF8.GetBytes(pair.Value.CertPem);
            return File(bytes, "application/x-pem-file", "mendako-ca.pem");
        }

        [HttpGet("rules")]
        public async Task<ActionResult<IReadOnlyList<ProxyRuleDto>>> GetRules(CancellationToken cancellationToken)
        {
            var rules = await repository.GetProxyRulesAsync(cancellationToken).ConfigureAwait(false);
            return Ok(rules);
        }

        [HttpPost("rules")]
        public async Task<ActionResult<ProxyRuleDto>> CreateRule(
            [FromBody] UpsertProxyRuleRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var created = await repository.UpsertProxyRuleAsync(null, request, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return Ok(created);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPut("rules/{id}")]
        public async Task<ActionResult<ProxyRuleDto>> UpdateRule(
            string id,
            [FromBody] UpsertProxyRuleRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var updated = await repository.UpsertProxyRuleAsync(id, request, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return Ok(updated);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpDelete("rules/{id}")]
        public async Task<ActionResult> DeleteRule(string id, CancellationToken cancellationToken)
        {
            try
            {
                await repository.DeleteProxyRuleAsync(id, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return NoContent();
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
        }

        [HttpGet("js-assets")]
        public async Task<ActionResult<IReadOnlyList<ProxyJsAssetDto>>> GetJsAssets(CancellationToken cancellationToken)
        {
            var assets = await repository.GetJsAssetsAsync(cancellationToken).ConfigureAwait(false);
            return Ok(assets);
        }

        [HttpPost("js-assets")]
        public async Task<ActionResult<ProxyJsAssetDto>> CreateJsAsset(
            [FromBody] UpsertProxyJsAssetRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var created = await repository.UpsertJsAssetAsync(null, request, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return Ok(created);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPost("js-assets/import-url")]
        public async Task<ActionResult<ImportJsAssetFromUrlResponse>> ImportJsAssetFromUrl(
            [FromBody] ImportJsAssetFromUrlRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.Url)
                || !Uri.TryCreate(request.Url.Trim(), UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || !string.IsNullOrEmpty(uri.UserInfo))
            {
                return BadRequest(new ApiErrorDto("Only valid http:// or https:// URLs without credentials are allowed."));
            }

            System.Net.IPAddress[] addresses;
            try
            {
                addresses = await System.Net.Dns.GetHostAddressesAsync(uri.DnsSafeHost, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return StatusCode(502, new ApiErrorDto($"DNS resolution failed: {ex.Message}"));
            }

            if (addresses.Length == 0 || addresses.Any(IsNonPublicIp))
            {
                return StatusCode(403, new ApiErrorDto("Blocked non-public target address (SSRF guard)."));
            }

            const int maxBytes = 2 * 1024 * 1024;
            byte[] bytes;
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            try
            {
                using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return StatusCode(502, new ApiErrorDto($"Remote server returned HTTP {(int)resp.StatusCode} (redirects are disabled for SSRF safety)."));
                }
                if (resp.Content.Headers.ContentLength is > maxBytes)
                {
                    return StatusCode(413, new ApiErrorDto("Remote script exceeds 2 MiB limit."));
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var mem = new MemoryStream();
                var buffer = new byte[16384];
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (mem.Length + read > maxBytes)
                    {
                        return StatusCode(413, new ApiErrorDto("Remote script exceeds 2 MiB limit."));
                    }
                    mem.Write(buffer, 0, read);
                }
                bytes = mem.ToArray();
            }
            catch (Exception ex)
            {
                return StatusCode(502, new ApiErrorDto($"Failed downloading script: {ex.Message}"));
            }

            var actualSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            if (!string.IsNullOrWhiteSpace(request.ExpectedSha256))
            {
                var expected = request.ExpectedSha256.Trim().ToLowerInvariant();
                if (expected.StartsWith("sha256:", StringComparison.Ordinal))
                {
                    expected = expected["sha256:".Length..].Trim();
                }

                var expectedBytes = System.Text.Encoding.ASCII.GetBytes(expected);
                var actualBytes = System.Text.Encoding.ASCII.GetBytes(actualSha256);
                if (expectedBytes.Length != actualBytes.Length
                    || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
                {
                    return BadRequest(new ApiErrorDto($"SHA-256 mismatch: expected '{expected}', got '{actualSha256}'."));
                }
            }

            var content = System.Text.Encoding.UTF8.GetString(bytes);
            var parsedName = ExtractUserScriptName(content);
            var fileBase = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
            if (fileBase.EndsWith(".user", StringComparison.OrdinalIgnoreCase))
            {
                fileBase = fileBase[..^5];
            }

            var finalName = !string.IsNullOrWhiteSpace(request.Name)
                ? request.Name.Trim()
                : (!string.IsNullOrWhiteSpace(parsedName) ? parsedName : (string.IsNullOrWhiteSpace(fileBase) ? "imported-script" : fileBase));

            var rawSlug = !string.IsNullOrWhiteSpace(request.Slug) ? request.Slug : finalName;
            var slugChars = rawSlug.Trim().ToLowerInvariant()
                .Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_' ? c : '-')
                .ToArray();
            var finalSlug = new string(slugChars).Trim('-');
            while (finalSlug.Contains("--", StringComparison.Ordinal))
            {
                finalSlug = finalSlug.Replace("--", "-", StringComparison.Ordinal);
            }
            if (string.IsNullOrEmpty(finalSlug))
            {
                finalSlug = $"imported-{actualSha256[..8]}";
            }

            // Append source & pin comment header only if not already present (store immutable local copy)
            try
            {
                var created = await repository.UpsertJsAssetAsync(
                    null,
                    new UpsertProxyJsAssetRequest(
                        Slug: finalSlug,
                        Name: finalName,
                        Enabled: true,
                        Content: content,
                        ContentType: "application/javascript; charset=utf-8",
                        CacheControl: "public, max-age=86400, stale-while-revalidate=604800",
                        Inline: request.Inline),
                    cancellationToken).ConfigureAwait(false);
                await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false);
                return CreatedAtAction(nameof(GetJsAssets), new ImportJsAssetFromUrlResponse(created, actualSha256, uri.ToString(), bytes.Length));
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        private static bool IsNonPublicIp(System.Net.IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            if (System.Net.IPAddress.IsLoopback(ip))
            {
                return true;
            }

            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                return b[0] == 0
                    || b[0] == 10
                    || b[0] == 127
                    || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                    || (b[0] == 169 && b[1] == 254)
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || b[0] >= 224;
            }

            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                var b = ip.GetAddressBytes();
                return ip.Equals(System.Net.IPAddress.IPv6Any)
                    || ip.IsIPv6LinkLocal
                    || ip.IsIPv6Multicast
                    || ip.IsIPv6SiteLocal
                    || (b[0] & 0xfe) == 0xfc; // ULA fc00::/7
            }

            return true;
        }

        private static string? ExtractUserScriptName(string content)
        {
            var start = content.IndexOf("// ==UserScript==", StringComparison.Ordinal);
            var end = content.IndexOf("// ==/UserScript==", StringComparison.Ordinal);
            if (start < 0 || end <= start)
            {
                return null;
            }

            var header = content[start..end];
            foreach (var rawLine in header.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("// @name", StringComparison.OrdinalIgnoreCase))
                {
                    var val = line["// @name".Length..].Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        return val;
                    }
                }
            }

            return null;
        }

        [HttpPut("js-assets/{id}")]
        public async Task<ActionResult<ProxyJsAssetDto>> UpdateJsAsset(
            string id,
            [FromBody] UpsertProxyJsAssetRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var updated = await repository.UpsertJsAssetAsync(id, request, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return Ok(updated);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpDelete("js-assets/{id}")]
        public async Task<ActionResult> DeleteJsAsset(string id, CancellationToken cancellationToken)
        {
            try
            {
                await repository.DeleteJsAssetAsync(id, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return NoContent();
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
        }

        [HttpGet("roto-scripts")]
        public async Task<ActionResult<IReadOnlyList<RotoScriptDto>>> GetRotoScripts(CancellationToken cancellationToken)
        {
            var scripts = await repository.GetRotoScriptsAsync(cancellationToken).ConfigureAwait(false);
            return Ok(scripts);
        }

        [HttpPost("roto-scripts")]
        public async Task<ActionResult<RotoScriptDto>> CreateRotoScript(
            [FromBody] UpsertRotoScriptRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var created = await repository.UpsertRotoScriptAsync(null, request, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return Ok(created);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPut("roto-scripts/{id}")]
        public async Task<ActionResult<RotoScriptDto>> UpdateRotoScript(
            string id,
            [FromBody] UpsertRotoScriptRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var updated = await repository.UpsertRotoScriptAsync(id, request, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return Ok(updated);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpDelete("roto-scripts/{id}")]
        public async Task<ActionResult> DeleteRotoScript(string id, CancellationToken cancellationToken)
        {
            try
            {
                await repository.DeleteRotoScriptAsync(id, cancellationToken).ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();
                return NoContent();
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new ApiErrorDto(ex.Message));
            }
        }

        [HttpPost("ech/generate")]
        public async Task<ActionResult> GenerateEchKey(
            [FromBody] GenerateEchKeyRequest? request,
            CancellationToken cancellationToken)
        {
            try
            {
                var settings = await repository.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
                var publicName = string.IsNullOrWhiteSpace(request?.PublicName)
                    ? settings.MitmEchPublicName
                    : request.PublicName.Trim();
                if (string.IsNullOrWhiteSpace(publicName))
                {
                    return BadRequest(new ApiErrorDto("ECH public name is required."));
                }

                var configId = request?.ConfigId ?? (byte)Random.Shared.Next(1, 255);
                var json = edgeService.GenerateEchKeyJson(publicName, configId);
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out var errProp))
                {
                    return BadRequest(new ApiErrorDto(errProp.GetString() ?? "ECH key generation failed."));
                }

                var echConfigB64 = root.GetProperty("ech_config_base64").GetString() ?? string.Empty;
                var echConfigListB64 = root.GetProperty("ech_config_list_base64").GetString() ?? string.Empty;
                var privKeyB64 = root.GetProperty("private_key_base64").GetString() ?? string.Empty;
                var returnedPublicName = root.GetProperty("public_name").GetString() ?? publicName;
                var returnedConfigId = root.GetProperty("config_id").GetByte();

                await repository
                    .SaveEchKeyPairAsync(returnedPublicName, echConfigB64, echConfigListB64, privKeyB64, cancellationToken)
                    .ConfigureAwait(false);
                if (!await edgeService.ReloadConfigurationAsync(cancellationToken).ConfigureAwait(false))
                    return ReloadFailure();

                return Ok(new
                {
                    config_id = returnedConfigId,
                    public_name = returnedPublicName,
                    ech_config_base64 = echConfigB64,
                    ech_config_list_base64 = echConfigListB64,
                });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(new ApiErrorDto(ex.Message));
            }
        }

        [HttpGet("roto-scripts/errors")]
        public ActionResult GetRotoCompileErrors()
        {
            var json = edgeService.GetRotoErrorsJson();
            return Content(json, "application/json");
        }

        [HttpGet("connections")]
        public ActionResult GetActiveConnections()
        {
            var json = edgeService.ListConnectionsJson();
            return Content(json, "application/json");
        }

        [HttpDelete("connections/{connId:long}")]
        public ActionResult KillConnection(long connId)
        {
            if (connId <= 0)
            {
                return BadRequest(new ApiErrorDto("Connection id must be positive."));
            }

            var rc = edgeService.KillConnection((ulong)connId);
            return rc switch
            {
                0 => NoContent(),
                1 => NotFound(new ApiErrorDto($"Connection '{connId}' not found.")),
                _ => StatusCode(500, new ApiErrorDto($"Native kill_connection failed with code {rc}.")),
            };
        }

        [HttpPatch("connections/{connId:long}/degradation")]
        public ActionResult SetConnectionDegradation(
            long connId,
            [FromBody] System.Text.Json.JsonElement profile)
        {
            if (connId <= 0)
            {
                return BadRequest(new ApiErrorDto("Connection id must be positive."));
            }

            if (profile.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return BadRequest(new ApiErrorDto("Degradation profile must be a JSON object."));
            }

            if (profile.TryGetProperty("loss_pct", out var lossProp))
            {
                if (lossProp.ValueKind != System.Text.Json.JsonValueKind.Number
                    || !lossProp.TryGetDouble(out var lossVal)
                    || !double.IsFinite(lossVal)
                    || lossVal < 0.0
                    || lossVal > 100.0)
                {
                    return BadRequest(new ApiErrorDto("loss_pct must be a finite number between 0 and 100."));
                }
            }

            foreach (var intField in new[] { "bandwidth_kbps", "latency_ms", "jitter_ms", "max_duration_sec", "stall_after_bytes" })
            {
                if (profile.TryGetProperty(intField, out var prop))
                {
                    if (prop.ValueKind != System.Text.Json.JsonValueKind.Number || !prop.TryGetUInt64(out _))
                    {
                        return BadRequest(new ApiErrorDto($"{intField} must be a non-negative integer."));
                    }
                }
            }

            var json = profile.GetRawText();
            var rc = edgeService.SetConnectionDegradation((ulong)connId, json);
            return rc switch
            {
                0 => NoContent(),
                1 => NotFound(new ApiErrorDto($"Connection '{connId}' not found.")),
                -3 => BadRequest(new ApiErrorDto("Invalid degradation profile payload.")),
                _ => StatusCode(500, new ApiErrorDto($"Native set_connection_degradation failed with code {rc}.")),
            };
        }

        private static SniRouteDto ToRouteDto(SniRoute r, IReadOnlyDictionary<Guid, string> listNames) =>
            ToRouteDto(r, r.DomainListId.HasValue && listNames.TryGetValue(r.DomainListId.Value, out var name) ? name : null);

        private static SniRouteDto ToRouteDto(SniRoute r, string? domainListName) => new(
            r.Id,
            r.Name,
            r.Enabled,
            r.Priority,
            r.Pattern,
            r.Protocols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            r.Target,
            r.Mode,
            r.ProxyProtocol,
            r.OutboundBind,
            r.ConnectTimeoutSecs,
            r.IdleTimeoutSecs,
            r.UpdatedAtUtc,
            r.RequireAuth,
            r.DomainListId,
            domainListName);

        private static NetworkTunnelDto ToTunnelDto(NetworkTunnel t) => new(
            t.Id,
            t.Name,
            t.Enabled,
            t.Protocol,
            t.ListenAddress,
            t.ListenPort,
            t.Target,
            t.OutboundBind,
            t.ProxyProtocol,
            t.ConnectTimeoutSecs,
            t.IdleTimeoutSecs,
            t.TcpNoDelay,
            t.TcpKeepAlive,
            t.UpdatedAtUtc);
    }
}
