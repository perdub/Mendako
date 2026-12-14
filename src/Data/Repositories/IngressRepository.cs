using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mendako.DTOs;
using Mendako.Models;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Repositories
{
    public class IngressRepository(
        AppContext context,
        SettingsRepository settingsRepository,
        Services.NetworkInterfaceMonitorService? interfaceMonitor = null)
    {
        public const string EnabledKey = "ingress_enabled";
        public const string HttpListenKey = "ingress_http_listen";
        public const string TlsListenKey = "ingress_tls_listen";
        public const string QuicListenKey = "ingress_quic_listen";
        public const string EmptySniActionKey = "ingress_empty_sni_action";
        public const string EmptySniTargetKey = "ingress_empty_sni_target";
        public const string DefaultPolicyKey = "ingress_default_policy";
        public const string DefaultTargetKey = "ingress_default_target";
        public const string ResolverModeKey = "ingress_resolver_mode";
        public const string ResolverServersKey = "ingress_resolver_servers";
        public const string ResolverIpv6Key = "ingress_resolver_ipv6";
        public const string HandshakeTimeoutMsKey = "ingress_handshake_timeout_ms";

        private static readonly JsonSerializerOptions SnakeJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public async Task<List<SniRoute>> GetRoutesAsync(CancellationToken cancellationToken = default)
        {
            return await context.SniRoutes
                .AsNoTracking()
                .OrderBy(r => r.Priority)
                .ThenBy(r => r.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<SniRoute> CreateRouteAsync(
            UpsertSniRouteRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            ValidatePattern(request.Pattern);

            var entity = new SniRoute
            {
                Name = request.Name?.Trim() ?? string.Empty,
                Enabled = request.Enabled,
                Priority = request.Priority,
                Pattern = request.Pattern.Trim(),
                Protocols = NormalizeProtocols(request.Protocols),
                Target = string.IsNullOrWhiteSpace(request.Target) ? null : request.Target.Trim(),
                Mode = NormalizeRouteMode(request.Mode),
                ProxyProtocol = NormalizeProxyProtocol(request.ProxyProtocol),
                OutboundBind = string.IsNullOrWhiteSpace(request.OutboundBind) ? null : request.OutboundBind.Trim(),
                ConnectTimeoutSecs = Math.Clamp(request.ConnectTimeoutSecs, 1, 60),
                IdleTimeoutSecs = Math.Clamp(request.IdleTimeoutSecs, 10, 86_400),
                UpdatedAtUtc = DateTime.UtcNow,
            };

            await context.SniRoutes.AddAsync(entity, cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return entity;
        }

        public async Task<SniRoute> UpdateRouteAsync(
            Guid id,
            UpsertSniRouteRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            ValidatePattern(request.Pattern);

            var entity = await context.SniRoutes
                .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"SNI route '{id}' not found.");

            entity.Name = request.Name?.Trim() ?? string.Empty;
            entity.Enabled = request.Enabled;
            entity.Priority = request.Priority;
            entity.Pattern = request.Pattern.Trim();
            entity.Protocols = NormalizeProtocols(request.Protocols);
            entity.Target = string.IsNullOrWhiteSpace(request.Target) ? null : request.Target.Trim();
            entity.Mode = NormalizeRouteMode(request.Mode);
            entity.ProxyProtocol = NormalizeProxyProtocol(request.ProxyProtocol);
            entity.OutboundBind = string.IsNullOrWhiteSpace(request.OutboundBind) ? null : request.OutboundBind.Trim();
            entity.ConnectTimeoutSecs = Math.Clamp(request.ConnectTimeoutSecs, 1, 60);
            entity.IdleTimeoutSecs = Math.Clamp(request.IdleTimeoutSecs, 10, 86_400);
            entity.UpdatedAtUtc = DateTime.UtcNow;

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return entity;
        }

        public async Task DeleteRouteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var entity = await context.SniRoutes
                .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"SNI route '{id}' not found.");

            context.SniRoutes.Remove(entity);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<List<NetworkTunnel>> GetTunnelsAsync(CancellationToken cancellationToken = default)
        {
            return await context.NetworkTunnels
                .AsNoTracking()
                .OrderBy(t => t.ListenPort)
                .ThenBy(t => t.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<NetworkTunnel> CreateTunnelAsync(
            UpsertNetworkTunnelRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            ValidateTunnelRequest(request);

            var entity = new NetworkTunnel
            {
                Name = request.Name?.Trim() ?? string.Empty,
                Enabled = request.Enabled,
                Protocol = NormalizeTunnelProtocol(request.Protocol),
                ListenAddress = NormalizeListenAddress(request.ListenAddress),
                ListenPort = request.ListenPort,
                Target = request.Target.Trim(),
                OutboundBind = string.IsNullOrWhiteSpace(request.OutboundBind) ? null : request.OutboundBind.Trim(),
                ProxyProtocol = NormalizeProxyProtocol(request.ProxyProtocol),
                ConnectTimeoutSecs = Math.Clamp(request.ConnectTimeoutSecs, 1, 60),
                IdleTimeoutSecs = Math.Clamp(request.IdleTimeoutSecs, 10, 86_400),
                TcpNoDelay = request.TcpNoDelay,
                TcpKeepAlive = request.TcpKeepAlive,
                UpdatedAtUtc = DateTime.UtcNow,
            };

            await context.NetworkTunnels.AddAsync(entity, cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return entity;
        }

        public async Task<NetworkTunnel> UpdateTunnelAsync(
            Guid id,
            UpsertNetworkTunnelRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            ValidateTunnelRequest(request);

            var entity = await context.NetworkTunnels
                .FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Tunnel '{id}' not found.");

            entity.Name = request.Name?.Trim() ?? string.Empty;
            entity.Enabled = request.Enabled;
            entity.Protocol = NormalizeTunnelProtocol(request.Protocol);
            entity.ListenAddress = NormalizeListenAddress(request.ListenAddress);
            entity.ListenPort = request.ListenPort;
            entity.Target = request.Target.Trim();
            entity.OutboundBind = string.IsNullOrWhiteSpace(request.OutboundBind) ? null : request.OutboundBind.Trim();
            entity.ProxyProtocol = NormalizeProxyProtocol(request.ProxyProtocol);
            entity.ConnectTimeoutSecs = Math.Clamp(request.ConnectTimeoutSecs, 1, 60);
            entity.IdleTimeoutSecs = Math.Clamp(request.IdleTimeoutSecs, 10, 86_400);
            entity.TcpNoDelay = request.TcpNoDelay;
            entity.TcpKeepAlive = request.TcpKeepAlive;
            entity.UpdatedAtUtc = DateTime.UtcNow;

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return entity;
        }

        public async Task DeleteTunnelAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var entity = await context.NetworkTunnels
                .FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Tunnel '{id}' not found.");

            context.NetworkTunnels.Remove(entity);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<IngressSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default)
        {
            var all = await settingsRepository.ReadAll(cancellationToken).ConfigureAwait(false);
            var map = all.ToDictionary(s => s.Key, s => s.Value, StringComparer.OrdinalIgnoreCase);

            static bool ReadBool(Dictionary<string, string?> m, string k, bool def) =>
                !m.TryGetValue(k, out var v) || string.IsNullOrWhiteSpace(v)
                    ? def
                    : !string.Equals(v.Trim(), "false", StringComparison.OrdinalIgnoreCase);

            static string ReadStr(Dictionary<string, string?> m, string k, string def) =>
                m.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : def;

            static int ReadInt(Dictionary<string, string?> m, string k, int def) =>
                m.TryGetValue(k, out var v) && int.TryParse(v, out var n) ? n : def;

            var serversRaw = ReadStr(map, ResolverServersKey, string.Empty);
            var servers = serversRaw
                .Split([',', ';', '\n', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();

            return new IngressSettingsDto(
                Enabled: ReadBool(map, EnabledKey, true),
                HttpListen: ReadStr(map, HttpListenKey, "0.0.0.0:80"),
                TlsListen: ReadStr(map, TlsListenKey, "0.0.0.0:443"),
                QuicListen: ReadStr(map, QuicListenKey, "0.0.0.0:443"),
                EmptySniAction: ReadStr(map, EmptySniActionKey, "drop"),
                EmptySniTarget: map.TryGetValue(EmptySniTargetKey, out var est) && !string.IsNullOrWhiteSpace(est) ? est.Trim() : null,
                DefaultPolicy: ReadStr(map, DefaultPolicyKey, "drop"),
                DefaultTarget: map.TryGetValue(DefaultTargetKey, out var dt) && !string.IsNullOrWhiteSpace(dt) ? dt.Trim() : null,
                ResolverMode: ReadStr(map, ResolverModeKey, "cloudflare_dot"),
                ResolverServers: servers,
                ResolverIpv6: ReadBool(map, ResolverIpv6Key, true),
                HandshakeTimeoutMs: Math.Clamp(ReadInt(map, HandshakeTimeoutMsKey, 3000), 250, 15_000));
        }

        public async Task<IngressSettingsDto> UpdateSettingsAsync(
            UpdateIngressSettingsRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);

            await settingsRepository.Write(EnabledKey, request.Enabled ? "true" : "false").ConfigureAwait(false);
            await settingsRepository.Write(HttpListenKey, request.HttpListen?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(TlsListenKey, request.TlsListen?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(QuicListenKey, request.QuicListen?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(EmptySniActionKey, NormalizeEmptyAction(request.EmptySniAction)).ConfigureAwait(false);
            await settingsRepository.Write(EmptySniTargetKey, request.EmptySniTarget?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(DefaultPolicyKey, NormalizeDefaultPolicy(request.DefaultPolicy)).ConfigureAwait(false);
            await settingsRepository.Write(DefaultTargetKey, request.DefaultTarget?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(ResolverModeKey, NormalizeResolverMode(request.ResolverMode)).ConfigureAwait(false);
            await settingsRepository.Write(
                ResolverServersKey,
                string.Join(",", (request.ResolverServers ?? []).Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s)))).ConfigureAwait(false);
            await settingsRepository.Write(ResolverIpv6Key, request.ResolverIpv6 ? "true" : "false").ConfigureAwait(false);
            await settingsRepository.Write(HandshakeTimeoutMsKey, Math.Clamp(request.HandshakeTimeoutMs, 250, 15_000).ToString()).ConfigureAwait(false);

            return await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<string> BuildNativeConfigJsonAsync(
            string kestrelHttpEndpoint,
            string kestrelHttpsEndpoint,
            string? kestrelUdsPath,
            bool isDebug,
            CancellationToken cancellationToken = default)
        {
            var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            var routes = await GetRoutesAsync(cancellationToken).ConfigureAwait(false);
            var tunnels = await GetTunnelsAsync(cancellationToken).ConfigureAwait(false);

            var listeners = new Dictionary<string, object?>
            {
                ["http_listen"] = string.IsNullOrWhiteSpace(settings.HttpListen) ? null : settings.HttpListen,
                ["tls_listen"] = string.IsNullOrWhiteSpace(settings.TlsListen) ? null : settings.TlsListen,
                ["quic_listen"] = string.IsNullOrWhiteSpace(settings.QuicListen) ? null : settings.QuicListen,
                ["kestrel_http"] = !OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(kestrelUdsPath)
                    ? $"unix:{kestrelUdsPath}"
                    : kestrelHttpEndpoint,
                ["kestrel_https"] = kestrelHttpsEndpoint,
                ["kestrel_proxy_protocol"] = "none",
            };

            var payload = new
            {
                log_level = isDebug ? "debug" : "info",
                listeners,
                sni_routes = routes.Select(r => new
                {
                    id = r.Id.ToString(),
                    name = r.Name,
                    enabled = r.Enabled,
                    pattern = r.Pattern,
                    protocols = r.Protocols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    target = r.Target,
                    mode = r.Mode,
                    proxy_protocol = r.ProxyProtocol,
                    outbound_bind = r.OutboundBind,
                    connect_timeout_secs = r.ConnectTimeoutSecs,
                    idle_timeout_secs = r.IdleTimeoutSecs,
                }).ToList(),
                empty_sni_action = settings.EmptySniAction,
                empty_sni_target = settings.EmptySniTarget,
                default_policy = settings.DefaultPolicy,
                default_target = settings.DefaultTarget,
                blocked_origin_ips = CollectNodeInterfaceIps(),
                raw_forwards = tunnels.Select(t => new
                {
                    id = t.Id.ToString(),
                    name = t.Name,
                    enabled = t.Enabled,
                    protocol = t.Protocol,
                    listen = FormatListenEndpoint(t.ListenAddress, t.ListenPort),
                    target = t.Target,
                    outbound_bind = t.OutboundBind,
                    proxy_protocol = t.ProxyProtocol,
                    connect_timeout_secs = t.ConnectTimeoutSecs,
                    idle_timeout_secs = t.IdleTimeoutSecs,
                    tcp_nodelay = t.TcpNoDelay,
                    tcp_keepalive = t.TcpKeepAlive,
                }).ToList(),
                dns_resolver = new
                {
                    mode = settings.ResolverMode,
                    custom_servers = settings.ResolverServers,
                    ipv6 = settings.ResolverIpv6,
                    timeout_secs = 5,
                    cache_size = 4096,
                },
                limits = new
                {
                    handshake_timeout_ms = settings.HandshakeTimeoutMs,
                },
            };

            return JsonSerializer.Serialize(payload, SnakeJsonOptions);
        }

        private static string FormatListenEndpoint(string address, int port)
        {
            var trimmed = address.Trim();
            if (trimmed.Contains(':', StringComparison.Ordinal) && !trimmed.StartsWith('['))
            {
                return $"[{trimmed}]:{port}";
            }
            return $"{trimmed}:{port}";
        }

        private List<string> CollectNodeInterfaceIps()
        {
            if (interfaceMonitor is null)
            {
                return [];
            }

            var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var iface in interfaceMonitor.CurrentInterfaces)
            {
                foreach (var cidr in iface.UnicastAddresses)
                {
                    var slash = cidr.IndexOf('/');
                    var raw = slash >= 0 ? cidr[..slash] : cidr;
                    var pct = raw.IndexOf('%');
                    if (pct >= 0)
                    {
                        raw = raw[..pct];
                    }

                    if (IPAddress.TryParse(raw, out var parsed)
                        && !IPAddress.IsLoopback(parsed)
                        && !parsed.IsIPv6LinkLocal)
                    {
                        ips.Add(parsed.ToString());
                    }
                }
            }

            return [.. ips.OrderBy(x => x, StringComparer.Ordinal)];
        }

        private static void ValidatePattern(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                throw new ArgumentException("SNI pattern cannot be empty.");
            }
        }

        private static void ValidateTunnelRequest(UpsertNetworkTunnelRequest req)
        {
            if (req.ListenPort is < 1 or > 65535)
            {
                throw new ArgumentException("Listen port must be between 1 and 65535.");
            }
            if (string.IsNullOrWhiteSpace(req.Target))
            {
                throw new ArgumentException("Tunnel target host:port cannot be empty.");
            }
        }

        private static string NormalizeProtocols(IReadOnlyList<string>? protocols)
        {
            if (protocols is null || protocols.Count == 0)
            {
                return "http,tls,quic";
            }
            var clean = protocols
                .Select(p => p.Trim().ToLowerInvariant())
                .Where(p => p is "http" or "tls" or "quic")
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return clean.Count == 0 ? "http,tls,quic" : string.Join(',', clean);
        }

        private static string NormalizeRouteMode(string? mode) =>
            mode?.Trim().ToLowerInvariant() switch
            {
                "socks5" => "socks5",
                "kestrel" => "kestrel",
                "drop" => "drop",
                _ => "direct",
            };

        private static string NormalizeProxyProtocol(string? pp) =>
            pp?.Trim().ToLowerInvariant() switch
            {
                "v1" => "v1",
                "v2" => "v2",
                _ => "none",
            };

        private static string NormalizeTunnelProtocol(string? proto) =>
            proto?.Trim().ToLowerInvariant() switch
            {
                "tcp" => "tcp",
                "udp" => "udp",
                _ => "both",
            };

        private static string NormalizeListenAddress(string? addr) =>
            string.IsNullOrWhiteSpace(addr) ? "0.0.0.0" : addr.Trim();

        private static string NormalizeEmptyAction(string? action) =>
            action?.Trim().ToLowerInvariant() switch
            {
                "kestrel" => "kestrel",
                "upstream" => "upstream",
                _ => "drop",
            };

        private static string NormalizeDefaultPolicy(string? policy) =>
            policy?.Trim().ToLowerInvariant() switch
            {
                "kestrel" => "kestrel",
                "drop" => "drop",
                "upstream" => "upstream",
                _ => "dynamic_sni",
            };

        private static string NormalizeResolverMode(string? mode) =>
            mode?.Trim().ToLowerInvariant() switch
            {
                "google_dot" => "google_dot",
                "custom_udp" => "custom_udp",
                _ => "cloudflare_dot",
            };
    }
}
