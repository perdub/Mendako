using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mendako.Dns.Filtering;
using Mendako.DTOs;
using Mendako.Models;
using Mendako.Services;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Repositories
{
    public class IngressRepository(
        AppContext context,
        SettingsRepository settingsRepository,
        NetworkInterfaceMonitorService? interfaceMonitor = null,
        DomainListStore? domainListStore = null)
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
        public const string AltTlsListenKey = "ingress_alt_tls_listen";
        public const string AltQuicListenKey = "ingress_alt_quic_listen";
        public const string DefaultDynamicRequireAuthKey = "ingress_default_dynamic_require_auth";
        public const string Ipv4SubnetKey = "ingress_ipv4_subnet";
        public const string Ipv4HmacAuthKey = "ingress_ipv4_hmac_auth";
        public const string Ipv6HmacPrefixKey = "ingress_ipv6_hmac_prefix";
        public const string Ipv6IidTopFixedBitsKey = "ingress_ipv6_iid_top_fixed_bits";
        public const string Ipv6IidTopFixedValueKey = "ingress_ipv6_iid_top_fixed_value";
        public const string Ipv6IidBottomFixedBitsKey = "ingress_ipv6_iid_bottom_fixed_bits";
        public const string Ipv6IidBottomFixedValueKey = "ingress_ipv6_iid_bottom_fixed_value";
        public const string Ipv6HmacSecretKey = "ingress_ipv6_hmac_secret";
        public const string Ipv6WindowSecsKey = "ingress_ipv6_window_secs";
        public const string Ipv4CgnatPrefixLenKey = "ingress_ipv4_cgnat_prefix_len";
        public const string SlidingExtendSecsKey = "ingress_sliding_extend_secs";
        public const string MaxAllowedEntriesKey = "ingress_max_allowed_entries";
        public const string AltPortGrantsAuthKey = "ingress_alt_port_grants_auth";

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
            await ValidateRouteRequestAsync(request, cancellationToken).ConfigureAwait(false);

            var entity = new SniRoute
            {
                Name = request.Name?.Trim() ?? string.Empty,
                Enabled = request.Enabled,
                Priority = request.Priority,
                Pattern = request.Pattern?.Trim() ?? string.Empty,
                DomainListId = request.DomainListId,
                Protocols = NormalizeProtocols(request.Protocols),
                Target = string.IsNullOrWhiteSpace(request.Target) ? null : request.Target.Trim(),
                Mode = NormalizeRouteMode(request.Mode),
                ProxyProtocol = NormalizeProxyProtocol(request.ProxyProtocol),
                OutboundBind = string.IsNullOrWhiteSpace(request.OutboundBind) ? null : request.OutboundBind.Trim(),
                ConnectTimeoutSecs = Math.Clamp(request.ConnectTimeoutSecs, 1, 60),
                IdleTimeoutSecs = Math.Clamp(request.IdleTimeoutSecs, 10, 86_400),
                RequireAuth = request.RequireAuth,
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
            await ValidateRouteRequestAsync(request, cancellationToken).ConfigureAwait(false);

            var entity = await context.SniRoutes
                .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"SNI route '{id}' not found.");

            entity.Name = request.Name?.Trim() ?? string.Empty;
            entity.Enabled = request.Enabled;
            entity.Priority = request.Priority;
            entity.Pattern = request.Pattern?.Trim() ?? string.Empty;
            entity.DomainListId = request.DomainListId;
            entity.Protocols = NormalizeProtocols(request.Protocols);
            entity.Target = string.IsNullOrWhiteSpace(request.Target) ? null : request.Target.Trim();
            entity.Mode = NormalizeRouteMode(request.Mode);
            entity.ProxyProtocol = NormalizeProxyProtocol(request.ProxyProtocol);
            entity.OutboundBind = string.IsNullOrWhiteSpace(request.OutboundBind) ? null : request.OutboundBind.Trim();
            entity.ConnectTimeoutSecs = Math.Clamp(request.ConnectTimeoutSecs, 1, 60);
            entity.IdleTimeoutSecs = Math.Clamp(request.IdleTimeoutSecs, 10, 86_400);
            entity.RequireAuth = request.RequireAuth;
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

            static string ReadListenEndpoint(Dictionary<string, string?> m, string k, string def) =>
                m.TryGetValue(k, out var v) && v is not null ? v.Trim() : def;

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
                HttpListen: ReadListenEndpoint(map, HttpListenKey, "[::]:80"),
                TlsListen: ReadListenEndpoint(map, TlsListenKey, "[::]:443"),
                QuicListen: ReadListenEndpoint(map, QuicListenKey, "[::]:443"),
                EmptySniAction: ReadStr(map, EmptySniActionKey, "kestrel"),
                EmptySniTarget: map.TryGetValue(EmptySniTargetKey, out var est) && !string.IsNullOrWhiteSpace(est) ? est.Trim() : null,
                DefaultPolicy: ReadStr(map, DefaultPolicyKey, "kestrel"),
                DefaultTarget: map.TryGetValue(DefaultTargetKey, out var dt) && !string.IsNullOrWhiteSpace(dt) ? dt.Trim() : null,
                ResolverMode: ReadStr(map, ResolverModeKey, "cloudflare_dot"),
                ResolverServers: servers,
                ResolverIpv6: ReadBool(map, ResolverIpv6Key, true),
                HandshakeTimeoutMs: Math.Clamp(ReadInt(map, HandshakeTimeoutMsKey, 3000), 250, 15_000),
                AltTlsListen: map.TryGetValue(AltTlsListenKey, out var altTls) && !string.IsNullOrWhiteSpace(altTls) ? altTls.Trim() : null,
                AltQuicListen: map.TryGetValue(AltQuicListenKey, out var altQuic) && !string.IsNullOrWhiteSpace(altQuic) ? altQuic.Trim() : null,
                DefaultDynamicRequireAuth: ReadBool(map, DefaultDynamicRequireAuthKey, true),
                Ipv4Subnet: map.TryGetValue(Ipv4SubnetKey, out var v4sub) && !string.IsNullOrWhiteSpace(v4sub) ? v4sub.Trim() : null,
                Ipv4HmacAuth: ReadBool(map, Ipv4HmacAuthKey, false),
                Ipv6HmacPrefix: map.TryGetValue(Ipv6HmacPrefixKey, out var v6p) && !string.IsNullOrWhiteSpace(v6p) ? v6p.Trim() : null,
                Ipv6IidTopFixedBits: Math.Clamp(ReadInt(map, Ipv6IidTopFixedBitsKey, 8), 0, 56),
                Ipv6IidTopFixedValue: ReadStr(map, Ipv6IidTopFixedValueKey, "67"),
                Ipv6IidBottomFixedBits: Math.Clamp(ReadInt(map, Ipv6IidBottomFixedBitsKey, 8), 0, 56),
                Ipv6IidBottomFixedValue: ReadStr(map, Ipv6IidBottomFixedValueKey, "67"),
                Ipv6HmacSecret: map.TryGetValue(Ipv6HmacSecretKey, out var sec) && !string.IsNullOrWhiteSpace(sec) ? sec.Trim() : null,
                Ipv6WindowSecs: Math.Clamp(ReadInt(map, Ipv6WindowSecsKey, 3600), 60, 86_400),
                Ipv4CgnatPrefixLen: Math.Clamp(ReadInt(map, Ipv4CgnatPrefixLenKey, 32), 24, 32),
                SlidingExtendSecs: Math.Clamp(ReadInt(map, SlidingExtendSecsKey, 300), 10, 86_400),
                MaxAllowedEntries: Math.Clamp(ReadInt(map, MaxAllowedEntriesKey, 65_536), 64, 1_000_000),
                AltPortGrantsAuth: ReadBool(map, AltPortGrantsAuthKey, false));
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
            await settingsRepository.Write(AltTlsListenKey, request.AltTlsListen?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(AltQuicListenKey, request.AltQuicListen?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(DefaultDynamicRequireAuthKey, request.DefaultDynamicRequireAuth ? "true" : "false").ConfigureAwait(false);
            await settingsRepository.Write(Ipv4SubnetKey, request.Ipv4Subnet?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(Ipv4HmacAuthKey, request.Ipv4HmacAuth ? "true" : "false").ConfigureAwait(false);
            await settingsRepository.Write(Ipv6HmacPrefixKey, request.Ipv6HmacPrefix?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(Ipv6IidTopFixedBitsKey, Math.Clamp(request.Ipv6IidTopFixedBits, 0, 56).ToString()).ConfigureAwait(false);
            await settingsRepository.Write(Ipv6IidTopFixedValueKey, request.Ipv6IidTopFixedValue?.Trim() ?? "67").ConfigureAwait(false);
            await settingsRepository.Write(Ipv6IidBottomFixedBitsKey, Math.Clamp(request.Ipv6IidBottomFixedBits, 0, 56).ToString()).ConfigureAwait(false);
            await settingsRepository.Write(Ipv6IidBottomFixedValueKey, request.Ipv6IidBottomFixedValue?.Trim() ?? "67").ConfigureAwait(false);
            await settingsRepository.Write(Ipv6HmacSecretKey, request.Ipv6HmacSecret?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(Ipv6WindowSecsKey, Math.Clamp(request.Ipv6WindowSecs, 60, 86_400).ToString()).ConfigureAwait(false);
            await settingsRepository.Write(Ipv4CgnatPrefixLenKey, Math.Clamp(request.Ipv4CgnatPrefixLen, 24, 32).ToString()).ConfigureAwait(false);
            await settingsRepository.Write(SlidingExtendSecsKey, Math.Clamp(request.SlidingExtendSecs, 10, 86_400).ToString()).ConfigureAwait(false);
            await settingsRepository.Write(MaxAllowedEntriesKey, Math.Clamp(request.MaxAllowedEntries, 64, 1_000_000).ToString()).ConfigureAwait(false);
            await settingsRepository.Write(AltPortGrantsAuthKey, request.AltPortGrantsAuth ? "true" : "false").ConfigureAwait(false);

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
                ["alt_tls_listen"] = string.IsNullOrWhiteSpace(settings.AltTlsListen) ? null : settings.AltTlsListen,
                ["alt_quic_listen"] = string.IsNullOrWhiteSpace(settings.AltQuicListen) ? null : settings.AltQuicListen,
                ["kestrel_http"] = !OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(kestrelUdsPath)
                    ? $"unix:{kestrelUdsPath}"
                    : kestrelHttpEndpoint,
                ["kestrel_https"] = kestrelHttpsEndpoint,
                ["kestrel_proxy_protocol"] = "v2",
            };

            var payload = new
            {
                log_level = isDebug ? "debug" : "info",
                listeners,
                auth = new
                {
                    ipv4_subnet = string.IsNullOrWhiteSpace(settings.Ipv4Subnet) ? null : settings.Ipv4Subnet,
                    ipv4_hmac_auth = settings.Ipv4HmacAuth,
                    ipv6_hmac_prefix = string.IsNullOrWhiteSpace(settings.Ipv6HmacPrefix) ? null : settings.Ipv6HmacPrefix,
                    ipv6_iid_top_fixed_bits = settings.Ipv6IidTopFixedBits,
                    ipv6_iid_top_fixed_value = settings.Ipv6IidTopFixedValue,
                    ipv6_iid_bottom_fixed_bits = settings.Ipv6IidBottomFixedBits,
                    ipv6_iid_bottom_fixed_value = settings.Ipv6IidBottomFixedValue,
                    ipv6_hmac_secret = string.IsNullOrWhiteSpace(settings.Ipv6HmacSecret) ? null : settings.Ipv6HmacSecret,
                    ipv6_window_secs = settings.Ipv6WindowSecs,
                    ipv4_cgnat_prefix_len = settings.Ipv4CgnatPrefixLen,
                    sliding_extend_secs = settings.SlidingExtendSecs,
                    max_allowed_entries = settings.MaxAllowedEntries,
                    alt_port_grants_auth = settings.AltPortGrantsAuth,
                },
                default_dynamic_require_auth = settings.DefaultDynamicRequireAuth,
                sni_routes = routes.Select(r => new
                {
                    id = r.Id.ToString(),
                    name = r.Name,
                    enabled = r.Enabled,
                    pattern = r.Pattern,
                    domain_list_id = r.DomainListId?.ToString(),
                    protocols = r.Protocols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    target = r.Target,
                    mode = r.Mode,
                    proxy_protocol = r.ProxyProtocol,
                    outbound_bind = r.OutboundBind,
                    connect_timeout_secs = r.ConnectTimeoutSecs,
                    idle_timeout_secs = r.IdleTimeoutSecs,
                    require_auth = r.RequireAuth,
                }).ToList(),
                domain_lists = await BuildExportedDomainListsAsync(routes, cancellationToken).ConfigureAwait(false),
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

        private async Task<Dictionary<string, object>> BuildExportedDomainListsAsync(
            IReadOnlyList<SniRoute> routes,
            CancellationToken cancellationToken)
        {
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            var referencedIds = routes
                .Where(r => r.Enabled && r.DomainListId.HasValue)
                .Select(r => r.DomainListId!.Value)
                .Distinct()
                .ToList();

            if (referencedIds.Count == 0)
            {
                return result;
            }

            List<DomainList>? fallbackLists = null;

            foreach (var listId in referencedIds)
            {
                DomainListStore.DomainListExportedRules? exported = null;
                if (domainListStore is null || !domainListStore.TryExportCompiledRules(listId, out exported) || exported is null)
                {
                    fallbackLists ??= await context.DomainLists.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
                    exported = BuildFallbackExportedRules(listId, fallbackLists);
                }

                if (exported is not null)
                {
                    result[listId.ToString()] = new
                    {
                        exact = exported.ExactDomains,
                        suffixes = exported.SuffixDomains,
                        exc_exact = exported.ExceptionExactDomains,
                        exc_suffixes = exported.ExceptionSuffixDomains,
                    };
                }
            }

            return result;
        }

        private static DomainListStore.DomainListExportedRules? BuildFallbackExportedRules(
            Guid targetListId,
            IReadOnlyList<DomainList> allLists)
        {
            var byId = allLists.ToDictionary(l => l.Id);
            if (!byId.TryGetValue(targetListId, out var root))
            {
                return null;
            }

            if (!root.Enabled)
            {
                return new DomainListStore.DomainListExportedRules(root.Id, root.Name, [], [], [], []);
            }

            var combined = new List<DomainPattern>();
            var visiting = new HashSet<Guid>();

            void Collect(Guid id)
            {
                if (!visiting.Add(id))
                {
                    return;
                }

                if (byId.TryGetValue(id, out var list) && list.Enabled)
                {
                    var domains = DomainListStore.DeserializeStringList(list.DomainsJson);
                    var excludes = DomainListStore.DeserializeStringList(list.ExcludeDomainsJson);
                    combined.AddRange(DomainListParser.ParseLines(domains, list.MatchSubdomains, includeExceptions: true));
                    combined.AddRange(DomainListParser.ParseLines(excludes, list.MatchSubdomains, includeExceptions: true, forceAsException: true));

                    foreach (var refId in DomainListStore.DeserializeGuidList(list.ReferencedListIdsJson))
                    {
                        Collect(refId);
                    }
                }

                visiting.Remove(id);
            }

            Collect(targetListId);
            return DomainListStore.BuildExportedRules(root.Id, root.Name, combined);
        }

        private async Task ValidateRouteRequestAsync(
            UpsertSniRouteRequest request,
            CancellationToken cancellationToken)
        {
            if (request.DomainListId.HasValue)
            {
                var exists = await context.DomainLists
                    .AsNoTracking()
                    .AnyAsync(l => l.Id == request.DomainListId.Value, cancellationToken)
                    .ConfigureAwait(false);
                if (!exists)
                {
                    throw new ArgumentException($"Virtual domain list '{request.DomainListId.Value}' was not found.");
                }

                return;
            }

            if (string.IsNullOrWhiteSpace(request.Pattern))
            {
                throw new ArgumentException("SNI pattern cannot be empty unless a domain list is selected.");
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
            string.IsNullOrWhiteSpace(addr) ? "::" : addr.Trim();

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
