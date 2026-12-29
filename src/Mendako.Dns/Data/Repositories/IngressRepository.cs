using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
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
        public const string MitmEnabledKey = "ingress_mitm_enabled";
        public const string MitmLeafKeyAlgorithmKey = "ingress_mitm_leaf_alg";
        public const string MitmMinTlsVersionKey = "ingress_mitm_min_tls";
        public const string MitmEnablePostQuantumKexKey = "ingress_mitm_pq_kex";
        public const string MitmEgressBrowserProfileKey = "ingress_mitm_browser_profile";
        public const string MitmLeafTtlDaysKey = "ingress_mitm_leaf_ttl_days";
        public const string MitmLeafCacheCapacityKey = "ingress_mitm_leaf_cache_cap";
        public const string MitmMirrorDomainSuffixKey = "ingress_mitm_mirror_suffix";
        public const string MitmEchEnabledKey = "ingress_mitm_ech_enabled";
        public const string MitmEchPublicNameKey = "ingress_mitm_ech_public_name";
        public const string MitmEchConfigBase64Key = "ingress_mitm_ech_config_b64";
        public const string MitmEchConfigListBase64Key = "ingress_mitm_ech_config_list_b64";
        public const string MitmEchPrivateKeyBase64Key = "ingress_mitm_ech_private_key_b64";
        public const string MitmEchPreviousConfigBase64Key = "ingress_mitm_ech_prev_config_b64";
        public const string MitmEchPreviousPrivateKeyBase64Key = "ingress_mitm_ech_prev_private_key_b64";
        public const string MitmEchClientEnabledKey = "ingress_mitm_ech_client_enabled";
        public const string MitmEchFallbackAddressKey = "ingress_mitm_ech_fallback_addr";
        public const string MitmCaCertPemKey = "ingress_mitm_ca_cert_pem";
        public const string MitmCaKeyPemKey = "ingress_mitm_ca_key_pem";
        public const string MitmCaAlgKey = "ingress_mitm_ca_alg";
        public const string MitmCaFingerprintKey = "ingress_mitm_ca_fingerprint";
        public const string MitmCaNotBeforeKey = "ingress_mitm_ca_not_before";
        public const string MitmCaNotAfterKey = "ingress_mitm_ca_not_after";
        public const string MitmCaSubjectKey = "ingress_mitm_ca_subject";
        public const string ProxyRulesJsonKey = "ingress_proxy_rules_json";
        public const string JsAssetsJsonKey = "ingress_js_assets_json";
        public const string RotoScriptsJsonKey = "ingress_roto_scripts_json";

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
                AltPortGrantsAuth: ReadBool(map, AltPortGrantsAuthKey, false),
                MitmEnabled: ReadBool(map, MitmEnabledKey, false),
                MitmLeafKeyAlgorithm: NormalizeMitmKeyAlgorithm(ReadStr(map, MitmLeafKeyAlgorithmKey, "ecdsa_p256")),
                MitmMinTlsVersion: NormalizeMitmMinTlsVersion(ReadStr(map, MitmMinTlsVersionKey, "tls12")),
                MitmEnablePostQuantumKex: ReadBool(map, MitmEnablePostQuantumKexKey, true),
                MitmEgressBrowserProfile: NormalizeMitmBrowserProfile(ReadStr(map, MitmEgressBrowserProfileKey, "default")),
                MitmLeafTtlDays: Math.Clamp(ReadInt(map, MitmLeafTtlDaysKey, 14), 1, 30),
                MitmLeafCacheCapacity: Math.Clamp(ReadInt(map, MitmLeafCacheCapacityKey, 4096), 64, 65_536),
                MitmMirrorDomainSuffix: map.TryGetValue(MitmMirrorDomainSuffixKey, out var msuf) && !string.IsNullOrWhiteSpace(msuf) ? msuf.Trim() : null,
                MitmEchEnabled: ReadBool(map, MitmEchEnabledKey, false),
                MitmEchPublicName: map.TryGetValue(MitmEchPublicNameKey, out var echPub) && !string.IsNullOrWhiteSpace(echPub) ? echPub.Trim() : null,
                MitmEchConfigListBase64: map.TryGetValue(MitmEchConfigListBase64Key, out var echCfg) && !string.IsNullOrWhiteSpace(echCfg) ? echCfg.Trim() : null,
                MitmEchClientEnabled: ReadBool(map, MitmEchClientEnabledKey, false),
                MitmEchFallbackAddress: map.TryGetValue(MitmEchFallbackAddressKey, out var echFb) && !string.IsNullOrWhiteSpace(echFb) ? echFb.Trim() : null);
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
            await settingsRepository.Write(MitmEnabledKey, request.MitmEnabled ? "true" : "false").ConfigureAwait(false);
            await settingsRepository.Write(MitmLeafKeyAlgorithmKey, NormalizeMitmKeyAlgorithm(request.MitmLeafKeyAlgorithm)).ConfigureAwait(false);
            await settingsRepository.Write(MitmMinTlsVersionKey, NormalizeMitmMinTlsVersion(request.MitmMinTlsVersion)).ConfigureAwait(false);
            await settingsRepository.Write(MitmEnablePostQuantumKexKey, request.MitmEnablePostQuantumKex ? "true" : "false").ConfigureAwait(false);
            await settingsRepository.Write(MitmEgressBrowserProfileKey, NormalizeMitmBrowserProfile(request.MitmEgressBrowserProfile)).ConfigureAwait(false);
            await settingsRepository.Write(MitmLeafTtlDaysKey, Math.Clamp(request.MitmLeafTtlDays, 1, 30).ToString()).ConfigureAwait(false);
            await settingsRepository.Write(MitmLeafCacheCapacityKey, Math.Clamp(request.MitmLeafCacheCapacity, 64, 65_536).ToString()).ConfigureAwait(false);
            await settingsRepository.Write(MitmMirrorDomainSuffixKey, request.MitmMirrorDomainSuffix?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(MitmEchEnabledKey, request.MitmEchEnabled ? "true" : "false").ConfigureAwait(false);
            await settingsRepository.Write(MitmEchPublicNameKey, request.MitmEchPublicName?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(MitmEchConfigListBase64Key, request.MitmEchConfigListBase64?.Trim() ?? string.Empty).ConfigureAwait(false);
            await settingsRepository.Write(MitmEchClientEnabledKey, request.MitmEchClientEnabled ? "true" : "false").ConfigureAwait(false);
            await settingsRepository.Write(MitmEchFallbackAddressKey, request.MitmEchFallbackAddress?.Trim() ?? string.Empty).ConfigureAwait(false);

            return await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task SaveEchKeyPairAsync(
            string publicName,
            string echConfigBase64,
            string echConfigListBase64,
            string privateKeyBase64,
            CancellationToken cancellationToken = default)
        {
            var (prevCfg, prevPriv, _, _) = await GetEchKeyMaterialAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(prevCfg) && !string.IsNullOrWhiteSpace(prevPriv))
            {
                await settingsRepository.Write(MitmEchPreviousConfigBase64Key, prevCfg).ConfigureAwait(false);
                await settingsRepository.Write(MitmEchPreviousPrivateKeyBase64Key, prevPriv).ConfigureAwait(false);
            }

            await settingsRepository.Write(MitmEchPublicNameKey, publicName.Trim()).ConfigureAwait(false);
            await settingsRepository.Write(MitmEchConfigBase64Key, echConfigBase64.Trim()).ConfigureAwait(false);
            await settingsRepository.Write(MitmEchConfigListBase64Key, echConfigListBase64.Trim()).ConfigureAwait(false);
            await settingsRepository.Write(MitmEchPrivateKeyBase64Key, privateKeyBase64.Trim()).ConfigureAwait(false);
        }

        private async Task<(string? ConfigBase64, string? PrivateKeyBase64, string? PrevConfigBase64, string? PrevPrivateKeyBase64)> GetEchKeyMaterialAsync(
            CancellationToken cancellationToken = default)
        {
            var all = await settingsRepository.ReadAll(cancellationToken).ConfigureAwait(false);
            var map = all.ToDictionary(s => s.Key, s => s.Value, StringComparer.OrdinalIgnoreCase);
            var cfg = map.TryGetValue(MitmEchConfigBase64Key, out var c) && !string.IsNullOrWhiteSpace(c) ? c.Trim() : null;
            var priv = map.TryGetValue(MitmEchPrivateKeyBase64Key, out var p) && !string.IsNullOrWhiteSpace(p) ? p.Trim() : null;
            var prevCfg = map.TryGetValue(MitmEchPreviousConfigBase64Key, out var pc) && !string.IsNullOrWhiteSpace(pc) ? pc.Trim() : null;
            var prevPriv = map.TryGetValue(MitmEchPreviousPrivateKeyBase64Key, out var pp) && !string.IsNullOrWhiteSpace(pp) ? pp.Trim() : null;
            return (cfg, priv, prevCfg, prevPriv);
        }

        public async Task<IngressCaInfoDto> GetCaInfoAsync(CancellationToken cancellationToken = default)
        {
            var all = await settingsRepository.ReadAll(cancellationToken).ConfigureAwait(false);
            var map = all.ToDictionary(s => s.Key, s => s.Value, StringComparer.OrdinalIgnoreCase);

            var hasCert = map.TryGetValue(MitmCaCertPemKey, out var certPem) && !string.IsNullOrWhiteSpace(certPem);
            var hasKey = map.TryGetValue(MitmCaKeyPemKey, out var keyPem) && !string.IsNullOrWhiteSpace(keyPem);
            if (!hasCert || !hasKey)
            {
                return new IngressCaInfoDto(
                    HasCa: false,
                    Subject: null,
                    Algorithm: null,
                    FingerprintSha256: null,
                    NotBeforeUtc: null,
                    NotAfterUtc: null);
            }

            DateTimeOffset? notBefore = map.TryGetValue(MitmCaNotBeforeKey, out var nbRaw)
                && DateTimeOffset.TryParse(nbRaw, out var nb) ? nb : null;
            DateTimeOffset? notAfter = map.TryGetValue(MitmCaNotAfterKey, out var naRaw)
                && DateTimeOffset.TryParse(naRaw, out var na) ? na : null;

            return new IngressCaInfoDto(
                HasCa: true,
                Subject: map.TryGetValue(MitmCaSubjectKey, out var subj) && !string.IsNullOrWhiteSpace(subj) ? subj.Trim() : null,
                Algorithm: map.TryGetValue(MitmCaAlgKey, out var alg) && !string.IsNullOrWhiteSpace(alg) ? alg.Trim() : null,
                FingerprintSha256: map.TryGetValue(MitmCaFingerprintKey, out var fp) && !string.IsNullOrWhiteSpace(fp) ? fp.Trim() : null,
                NotBeforeUtc: notBefore,
                NotAfterUtc: notAfter);
        }

        public async Task<(string CertPem, string KeyPem)?> GetCaPemPairAsync(CancellationToken cancellationToken = default)
        {
            var all = await settingsRepository.ReadAll(cancellationToken).ConfigureAwait(false);
            var map = all.ToDictionary(s => s.Key, s => s.Value, StringComparer.OrdinalIgnoreCase);

            if (!map.TryGetValue(MitmCaCertPemKey, out var certPem) || string.IsNullOrWhiteSpace(certPem)
                || !map.TryGetValue(MitmCaKeyPemKey, out var keyPem) || string.IsNullOrWhiteSpace(keyPem))
            {
                return null;
            }

            return (certPem, keyPem);
        }

        public async Task<IngressCaInfoDto> ReissueCaAsync(
            string? algorithm,
            string? commonName,
            int validityDays = 3650,
            CancellationToken cancellationToken = default)
        {
            var normalizedAlg = NormalizeMitmKeyAlgorithm(algorithm);
            var cn = string.IsNullOrWhiteSpace(commonName) ? "Mendako Local Intermediate CA" : commonName.Trim();
            var clampedDays = Math.Clamp(validityDays, 1, 36_500);
            var subjectName = new X500DistinguishedName($"CN={cn}");
            var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
            var notAfter = DateTimeOffset.UtcNow.AddDays(clampedDays);

            string certPem;
            string keyPem;
            string fingerprintSha256;
            string subject;

            switch (normalizedAlg)
            {
                case "ecdsa_p384":
                {
                    using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
                    var req = new CertificateRequest(subjectName, ecdsa, HashAlgorithmName.SHA384);
                    ConfigureCaExtensions(req);
                    using var cert = req.CreateSelfSigned(notBefore, notAfter);
                    certPem = cert.ExportCertificatePem();
                    keyPem = ecdsa.ExportPkcs8PrivateKeyPem();
                    fingerprintSha256 = Convert.ToHexString(SHA256.HashData(cert.RawData));
                    subject = cert.Subject;
                    notBefore = cert.NotBefore.ToUniversalTime();
                    notAfter = cert.NotAfter.ToUniversalTime();
                    break;
                }
                case "rsa_2048":
                {
                    using var rsa = RSA.Create(2048);
                    var req = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    ConfigureCaExtensions(req);
                    using var cert = req.CreateSelfSigned(notBefore, notAfter);
                    certPem = cert.ExportCertificatePem();
                    keyPem = rsa.ExportPkcs8PrivateKeyPem();
                    fingerprintSha256 = Convert.ToHexString(SHA256.HashData(cert.RawData));
                    subject = cert.Subject;
                    notBefore = cert.NotBefore.ToUniversalTime();
                    notAfter = cert.NotAfter.ToUniversalTime();
                    break;
                }
                default:
                {
                    using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    var req = new CertificateRequest(subjectName, ecdsa, HashAlgorithmName.SHA256);
                    ConfigureCaExtensions(req);
                    using var cert = req.CreateSelfSigned(notBefore, notAfter);
                    certPem = cert.ExportCertificatePem();
                    keyPem = ecdsa.ExportPkcs8PrivateKeyPem();
                    fingerprintSha256 = Convert.ToHexString(SHA256.HashData(cert.RawData));
                    subject = cert.Subject;
                    notBefore = cert.NotBefore.ToUniversalTime();
                    notAfter = cert.NotAfter.ToUniversalTime();
                    break;
                }
            }

            await settingsRepository.Write(MitmCaCertPemKey, certPem).ConfigureAwait(false);
            await settingsRepository.Write(MitmCaKeyPemKey, keyPem).ConfigureAwait(false);
            await settingsRepository.Write(MitmCaAlgKey, normalizedAlg).ConfigureAwait(false);
            await settingsRepository.Write(MitmCaFingerprintKey, fingerprintSha256).ConfigureAwait(false);
            await settingsRepository.Write(MitmCaNotBeforeKey, notBefore.ToString("O")).ConfigureAwait(false);
            await settingsRepository.Write(MitmCaNotAfterKey, notAfter.ToString("O")).ConfigureAwait(false);
            await settingsRepository.Write(MitmCaSubjectKey, subject).ConfigureAwait(false);

            return new IngressCaInfoDto(
                HasCa: true,
                Subject: subject,
                Algorithm: normalizedAlg,
                FingerprintSha256: fingerprintSha256,
                NotBeforeUtc: notBefore,
                NotAfterUtc: notAfter);
        }

        private static void ConfigureCaExtensions(CertificateRequest request)
        {
            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(
                    certificateAuthority: true,
                    hasPathLengthConstraint: true,
                    pathLengthConstraint: 0,
                    critical: true));
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
                    critical: true));
            request.CertificateExtensions.Add(
                new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));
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
            var caPair = await GetCaPemPairAsync(cancellationToken).ConfigureAwait(false);
            var (echConfigBase64, echPrivateKeyBase64, echPrevConfigBase64, echPrevPrivateKeyBase64) = await GetEchKeyMaterialAsync(cancellationToken).ConfigureAwait(false);
            var proxyRules = await GetProxyRulesAsync(cancellationToken).ConfigureAwait(false);
            var jsAssets = await GetJsAssetsAsync(cancellationToken).ConfigureAwait(false);
            var rotoScripts = await GetRotoScriptsAsync(cancellationToken).ConfigureAwait(false);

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
                schema_version = 2,
                log_level = isDebug ? "debug" : "info",
                listeners,
                mitm = new
                {
                    enabled = settings.MitmEnabled,
                    leaf_key_algorithm = settings.MitmLeafKeyAlgorithm,
                    min_tls_version = settings.MitmMinTlsVersion,
                    enable_post_quantum_kex = settings.MitmEnablePostQuantumKex,
                    egress_browser_profile = settings.MitmEgressBrowserProfile,
                    leaf_ttl_days = settings.MitmLeafTtlDays,
                    leaf_cache_capacity = settings.MitmLeafCacheCapacity,
                    mirror_domain_suffix = string.IsNullOrWhiteSpace(settings.MitmMirrorDomainSuffix) ? null : settings.MitmMirrorDomainSuffix,
                    ech_enabled = settings.MitmEchEnabled,
                    ech_public_name = string.IsNullOrWhiteSpace(settings.MitmEchPublicName) ? null : settings.MitmEchPublicName,
                    ech_config_base64 = echConfigBase64,
                    ech_config_list_base64 = string.IsNullOrWhiteSpace(settings.MitmEchConfigListBase64) ? null : settings.MitmEchConfigListBase64,
                    ech_private_key_base64 = echPrivateKeyBase64,
                    ech_previous_config_base64 = echPrevConfigBase64,
                    ech_previous_private_key_base64 = echPrevPrivateKeyBase64,
                    ech_client_enabled = settings.MitmEchClientEnabled,
                    ech_fallback_address = string.IsNullOrWhiteSpace(settings.MitmEchFallbackAddress) ? null : settings.MitmEchFallbackAddress,
                    ca_cert_pem = caPair?.CertPem,
                    ca_key_pem = caPair?.KeyPem,
                },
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
                proxy_rules = proxyRules,
                js_assets = jsAssets,
                roto_scripts = rotoScripts,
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
                "terminate" => "terminate",
                _ => "direct",
            };

        private static string NormalizeMitmKeyAlgorithm(string? alg) =>
            alg?.Trim().ToLowerInvariant() switch
            {
                "ecdsa_p384" => "ecdsa_p384",
                "rsa_2048" => "rsa_2048",
                _ => "ecdsa_p256",
            };

        private static string NormalizeMitmMinTlsVersion(string? version) =>
            version?.Trim().ToLowerInvariant() switch
            {
                "tls13" => "tls13",
                _ => "tls12",
            };

        private static string NormalizeMitmBrowserProfile(string? profile) =>
            profile?.Trim().ToLowerInvariant() switch
            {
                "chrome" => "chrome",
                "firefox" => "firefox",
                "safari" => "safari",
                _ => "default",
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

        public async Task<IReadOnlyList<ProxyRuleDto>> GetProxyRulesAsync(CancellationToken cancellationToken = default)
        {
            var list = await ReadJsonListAsync<ProxyRuleDto>(ProxyRulesJsonKey, cancellationToken).ConfigureAwait(false);
            return list
                .OrderBy(r => r.Priority)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public async Task<ProxyRuleDto> UpsertProxyRuleAsync(
            string? id,
            UpsertProxyRuleRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            ValidateRegexPattern(request.HostPattern, "HostPattern", required: true);
            ValidateRegexPattern(request.PathPattern, "PathPattern", required: false);

            var list = await ReadJsonListAsync<ProxyRuleDto>(ProxyRulesJsonKey, cancellationToken).ConfigureAwait(false);
            var effectiveId = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id.Trim();
            var normalizedAction = NormalizeProxyRuleAction(request.Action);
            var normalizedPosition = string.IsNullOrWhiteSpace(request.InjectPosition)
                ? null
                : NormalizeInjectPosition(request.InjectPosition);

            var dto = new ProxyRuleDto(
                Id: effectiveId,
                Name: request.Name?.Trim() ?? string.Empty,
                Enabled: request.Enabled,
                Priority: request.Priority,
                HostPattern: request.HostPattern.Trim(),
                PathPattern: string.IsNullOrWhiteSpace(request.PathPattern) ? null : request.PathPattern.Trim(),
                Action: normalizedAction,
                BlockStatus: request.BlockStatus,
                BlockBody: request.BlockBody,
                RedirectUrl: string.IsNullOrWhiteSpace(request.RedirectUrl) ? null : request.RedirectUrl.Trim(),
                RedirectStatus: request.RedirectStatus,
                RewritePathFrom: request.RewritePathFrom,
                RewritePathTo: request.RewritePathTo,
                SetRequestHeaders: request.SetRequestHeaders,
                RemoveRequestHeaders: request.RemoveRequestHeaders,
                SetResponseHeaders: request.SetResponseHeaders,
                RemoveResponseHeaders: request.RemoveResponseHeaders,
                InjectJsSlugs: request.InjectJsSlugs?
                    .Select(NormalizeSlug)
                    .Distinct(StringComparer.Ordinal)
                    .ToList(),
                InjectPosition: normalizedPosition,
                StripCsp: request.StripCsp,
                ReplaceBodyFind: request.ReplaceBodyFind,
                ReplaceBodyWith: request.ReplaceBodyWith,
                ReplaceBodyEnabled: request.ReplaceBodyEnabled,
                UpdatedAtUtc: DateTimeOffset.UtcNow);

            var existingIndex = list.FindIndex(r => string.Equals(r.Id, effectiveId, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                list[existingIndex] = dto;
            }
            else
            {
                list.Add(dto);
            }

            await WriteJsonListAsync(ProxyRulesJsonKey, list).ConfigureAwait(false);
            return dto;
        }

        public async Task DeleteProxyRuleAsync(string id, CancellationToken cancellationToken = default)
        {
            var list = await ReadJsonListAsync<ProxyRuleDto>(ProxyRulesJsonKey, cancellationToken).ConfigureAwait(false);
            var removed = list.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                throw new KeyNotFoundException($"Proxy rule '{id}' not found.");
            }

            await WriteJsonListAsync(ProxyRulesJsonKey, list).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<ProxyJsAssetDto>> GetJsAssetsAsync(CancellationToken cancellationToken = default)
        {
            var list = await ReadJsonListAsync<ProxyJsAssetDto>(JsAssetsJsonKey, cancellationToken).ConfigureAwait(false);
            return list
                .OrderBy(a => a.Slug, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public async Task<ProxyJsAssetDto> UpsertJsAssetAsync(
            string? id,
            UpsertProxyJsAssetRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            var normalizedSlug = NormalizeSlug(request.Slug);

            var list = await ReadJsonListAsync<ProxyJsAssetDto>(JsAssetsJsonKey, cancellationToken).ConfigureAwait(false);
            var effectiveId = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id.Trim();

            var duplicate = list.FirstOrDefault(a =>
                string.Equals(a.Slug, normalizedSlug, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(a.Id, effectiveId, StringComparison.OrdinalIgnoreCase));
            if (duplicate is not null)
            {
                throw new ArgumentException($"JS asset slug '{normalizedSlug}' is already in use.");
            }

            var dto = new ProxyJsAssetDto(
                Id: effectiveId,
                Slug: normalizedSlug,
                Name: request.Name?.Trim() ?? string.Empty,
                Enabled: request.Enabled,
                Content: request.Content ?? string.Empty,
                ContentType: string.IsNullOrWhiteSpace(request.ContentType)
                    ? "application/javascript; charset=utf-8"
                    : request.ContentType.Trim(),
                CacheControl: string.IsNullOrWhiteSpace(request.CacheControl)
                    ? "public, max-age=300"
                    : request.CacheControl.Trim(),
                UpdatedAtUtc: DateTimeOffset.UtcNow,
                Inline: request.Inline);

            var existingIndex = list.FindIndex(a => string.Equals(a.Id, effectiveId, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                list[existingIndex] = dto;
            }
            else
            {
                list.Add(dto);
            }

            await WriteJsonListAsync(JsAssetsJsonKey, list).ConfigureAwait(false);
            return dto;
        }

        public async Task DeleteJsAssetAsync(string id, CancellationToken cancellationToken = default)
        {
            var list = await ReadJsonListAsync<ProxyJsAssetDto>(JsAssetsJsonKey, cancellationToken).ConfigureAwait(false);
            var removed = list.RemoveAll(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                throw new KeyNotFoundException($"JS asset '{id}' not found.");
            }

            await WriteJsonListAsync(JsAssetsJsonKey, list).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<RotoScriptDto>> GetRotoScriptsAsync(CancellationToken cancellationToken = default)
        {
            var list = await ReadJsonListAsync<RotoScriptDto>(RotoScriptsJsonKey, cancellationToken).ConfigureAwait(false);
            return list
                .OrderBy(s => s.Priority)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public async Task<RotoScriptDto> UpsertRotoScriptAsync(
            string? id,
            UpsertRotoScriptRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            ValidateRegexPattern(request.HostPattern, "HostPattern", required: true);
            ValidateRegexPattern(request.PathPattern, "PathPattern", required: false);

            var list = await ReadJsonListAsync<RotoScriptDto>(RotoScriptsJsonKey, cancellationToken).ConfigureAwait(false);
            var effectiveId = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id.Trim();

            var dto = new RotoScriptDto(
                Id: effectiveId,
                Name: request.Name?.Trim() ?? string.Empty,
                Enabled: request.Enabled,
                Priority: request.Priority,
                HostPattern: request.HostPattern.Trim(),
                PathPattern: string.IsNullOrWhiteSpace(request.PathPattern) ? null : request.PathPattern.Trim(),
                Source: request.Source ?? string.Empty,
                LastCompileError: string.IsNullOrWhiteSpace(request.LastCompileError) ? null : request.LastCompileError,
                UpdatedAtUtc: DateTimeOffset.UtcNow);

            var existingIndex = list.FindIndex(s => string.Equals(s.Id, effectiveId, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                list[existingIndex] = dto;
            }
            else
            {
                list.Add(dto);
            }

            await WriteJsonListAsync(RotoScriptsJsonKey, list).ConfigureAwait(false);
            return dto;
        }

        public async Task DeleteRotoScriptAsync(string id, CancellationToken cancellationToken = default)
        {
            var list = await ReadJsonListAsync<RotoScriptDto>(RotoScriptsJsonKey, cancellationToken).ConfigureAwait(false);
            var removed = list.RemoveAll(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                throw new KeyNotFoundException($"Roto script '{id}' not found.");
            }

            await WriteJsonListAsync(RotoScriptsJsonKey, list).ConfigureAwait(false);
        }

        private async Task<List<T>> ReadJsonListAsync<T>(string key, CancellationToken cancellationToken)
        {
            var all = await settingsRepository.ReadAll(cancellationToken).ConfigureAwait(false);
            var raw = all.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase))?.Value;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<T>>(raw, SnakeJsonOptions) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }

        private Task WriteJsonListAsync<T>(string key, List<T> items)
        {
            var json = JsonSerializer.Serialize(items, SnakeJsonOptions);
            return settingsRepository.Write(key, json);
        }

        private static void ValidateRegexPattern(string? pattern, string fieldName, bool required)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                if (required)
                {
                    throw new ArgumentException($"{fieldName} cannot be empty.");
                }
                return;
            }

            try
            {
                _ = new Regex(pattern.Trim(), RegexOptions.None, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"Invalid regex in {fieldName}: {ex.Message}", ex);
            }
        }

        private static string NormalizeSlug(string? slug)
        {
            if (string.IsNullOrWhiteSpace(slug))
            {
                throw new ArgumentException("JS asset slug cannot be empty.");
            }

            var lower = slug.Trim().ToLowerInvariant();
            var cleaned = Regex.Replace(lower, @"[\s_]+", "-");
            cleaned = Regex.Replace(cleaned, @"[^a-z0-9-]", string.Empty);
            cleaned = Regex.Replace(cleaned, @"-+", "-").Trim('-');
            if (string.IsNullOrEmpty(cleaned))
            {
                throw new ArgumentException("JS asset slug must contain at least one lowercase alphanumeric character.");
            }

            return cleaned;
        }

        private static string NormalizeProxyRuleAction(string? action) =>
            action?.Trim().ToLowerInvariant() switch
            {
                "block" => "block",
                "redirect" => "redirect",
                "inject_js" => "inject_js",
                _ => "modify",
            };

        private static string NormalizeInjectPosition(string? position) =>
            position?.Trim().ToLowerInvariant() switch
            {
                "head_start" => "head_start",
                "head_end" => "head_end",
                "body_start" => "body_start",
                _ => "body_end",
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
