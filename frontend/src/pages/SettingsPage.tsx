import { useEffect, useMemo, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import { Search } from 'lucide-react';
import { api, type ServerSetting } from '../api/client';
import {
  ACCENT_THEMES,
  type AccentThemeId,
  type EdgeKind,
  type FrontendSettings,
} from '../settings/storage';

interface SettingsPageProps {
  visualSettings: FrontendSettings;
  onChangeVisual: (next: FrontendSettings) => void;
  serverSettings: ServerSetting[];
  onServerSettingsChanged: () => Promise<void>;
  onRestartHost: () => Promise<void>;
  onResetDatabase: () => Promise<void>;
}

interface SectionMeta {
  id: string;
  title: string;
  group: 'Visual' | 'Server';
  keywords: string;
}

const SECTIONS: SectionMeta[] = [
  {
    id: 'appearance',
    title: 'Color Theme',
    group: 'Visual',
    keywords: 'color theme accent scheme palette green blue amber violet rose monochrome custom',
  },
  {
    id: 'pipeline-visual',
    title: 'Pipeline Graph',
    group: 'Visual',
    keywords: 'pipeline visual preview animated dashed solid lines edges style color smoothstep bezier step straight',
  },
  {
    id: 'dns-plain',
    title: 'Plain DNS',
    group: 'Server',
    keywords: 'dns plain udp tcp listener listen address bind ip port 53',
  },
  {
    id: 'dns-dot',
    title: 'DNS-over-TLS (DoT)',
    group: 'Server',
    keywords: 'dot dns over tls tcp encrypted port 853 certificate sni',
  },
  {
    id: 'dns-doq',
    title: 'DNS-over-QUIC (DoQ)',
    group: 'Server',
    keywords: 'doq dns over quic udp encrypted port 853 certificate sni',
  },
  {
    id: 'dns-doh',
    title: 'DNS-over-HTTPS (DoH)',
    group: 'Server',
    keywords: 'doh dns over https endpoint dns-query',
  },
  {
    id: 'dns-logging',
    title: 'DNS Logging',
    group: 'Server',
    keywords: 'dns query logging logs history',
  },
  {
    id: 'metrics-telemetry',
    title: 'Metrics & Telemetry',
    group: 'Server',
    keywords: 'metrics telemetry counters stats cpu memory gc overview',
  },
  {
    id: 'security',
    title: 'Admin Password',
    group: 'Server',
    keywords: 'password auth login admin security argon2 change',
  },
  {
    id: 'danger-zone',
    title: 'Host & Database Reset',
    group: 'Server',
    keywords: 'restart reboot host reset wipe delete database tables migrations factory',
  },
];

const EDGE_OPTIONS: { value: EdgeKind; label: string }[] = [
  { value: 'smoothstep', label: 'Smoothstep (rounded orthogonal)' },
  { value: 'default', label: 'Bezier (curved)' },
  { value: 'step', label: 'Step (sharp orthogonal)' },
  { value: 'straight', label: 'Straight' },
];

function getSettingMap(list: ServerSetting[]): Map<string, string> {
  const map = new Map<string, string>();
  for (const item of list) {
    map.set(item.key, item.value ?? '');
  }
  return map;
}

function readBool(map: Map<string, string>, key: string, fallback: boolean): boolean {
  const raw = map.get(key);
  if (raw === undefined || raw === '') return fallback;
  return raw.toLowerCase() === 'true';
}

function readStr(map: Map<string, string>, key: string, fallback: string): string {
  const raw = map.get(key);
  return raw !== undefined && raw !== '' ? raw : fallback;
}

function buildPreviewEdgePath(edgeType: EdgeKind): string {
  // Connects left node output (140, 44) to right node input (252, 86)
  switch (edgeType) {
    case 'straight':
      return 'M 140 44 L 252 86';
    case 'default':
      return 'M 140 44 C 196 44, 196 86, 252 86';
    case 'step':
      return 'M 140 44 L 196 44 L 196 86 L 252 86';
    case 'smoothstep':
    default:
      return 'M 140 44 L 188 44 Q 196 44 196 52 L 196 78 Q 196 86 204 86 L 252 86';
  }
}

function PipelineVisualPreview({
  edgeType,
  animatedEdges,
  edgeColor,
}: {
  edgeType: EdgeKind;
  animatedEdges: boolean;
  edgeColor: string;
}) {
  const validColor = /^#[0-9a-fA-F]{6}$/.test(edgeColor) ? edgeColor : '#a1a1aa';
  const path = buildPreviewEdgePath(edgeType);

  return (
    <div
      className="relative h-36 w-full max-w-md overflow-hidden rounded border border-[#2f2f2f] bg-[#1e1e1e]"
      style={{
        backgroundImage:
          'linear-gradient(to right, #252525 1px, transparent 1px), linear-gradient(to bottom, #252525 1px, transparent 1px)',
        backgroundSize: '20px 20px',
      }}
    >
      <svg viewBox="0 0 390 130" className="h-full w-full">
        <defs>
          <marker
            id="preview-arrow"
            markerWidth="10"
            markerHeight="10"
            refX="7"
            refY="3.5"
            orient="auto"
          >
            <polygon points="0 0, 8 3.5, 0 7" fill={validColor} />
          </marker>
        </defs>

        {/* Source Mini Node */}
        <g transform="translate(22, 24)">
          <rect
            width="118"
            height="40"
            rx="5"
            fill="#181818"
            stroke="#3c3c3c"
            strokeWidth="1"
          />
          <text
            x="59"
            y="24"
            textAnchor="middle"
            fill="#ffffff"
            fontSize="11"
            fontWeight="500"
          >
            DnsEnter
          </text>
          <circle cx="118" cy="20" r="3.5" fill="#ffffff" stroke="#181818" strokeWidth="1" />
        </g>

        {/* Preview Edge */}
        <path
          d={path}
          fill="none"
          stroke={validColor}
          strokeWidth="1.75"
          strokeDasharray={animatedEdges ? '6 4' : undefined}
          markerEnd="url(#preview-arrow)"
        >
          {animatedEdges && (
            <animate
              attributeName="stroke-dashoffset"
              from="10"
              to="0"
              dur="0.55s"
              repeatCount="indefinite"
            />
          )}
        </path>

        {/* Target Mini Node */}
        <g transform="translate(252, 66)">
          <rect
            width="118"
            height="40"
            rx="5"
            fill="#181818"
            stroke="var(--accent)"
            strokeWidth="1"
          />
          <rect x="0" y="0" width="118" height="4" rx="2" fill="var(--accent)" />
          <circle cx="0" cy="20" r="3.5" fill="#ffffff" stroke="#181818" strokeWidth="1" />
          <text
            x="59"
            y="25"
            textAnchor="middle"
            fill="#ffffff"
            fontSize="11"
            fontWeight="500"
          >
            DomainFilter
          </text>
        </g>
      </svg>

      <div className="pointer-events-none absolute right-2 top-1.5 font-mono text-[10px] text-zinc-500">
        {edgeType} · {animatedEdges ? 'animated' : 'solid'}
      </div>
    </div>
  );
}

export function SettingsPage({
  visualSettings,
  onChangeVisual,
  serverSettings,
  onServerSettingsChanged,
  onRestartHost,
  onResetDatabase,
}: SettingsPageProps) {
  const scrollContainerRef = useRef<HTMLDivElement>(null);
  const sectionRefs = useRef<Record<string, HTMLElement | null>>({});

  const [search, setSearch] = useState('');
  const [activeSection, setActiveSection] = useState<string>('appearance');
  const [mobileNavOpen, setMobileNavOpen] = useState(false);

  // Visual state
  const [themeDraft, setThemeDraft] = useState<AccentThemeId>(visualSettings.accentTheme);
  const [customColorDraft, setCustomColorDraft] = useState(visualSettings.customAccentColor);
  const [themeStatus, setThemeStatus] = useState<string | null>(null);

  const [visualDraft, setVisualDraft] = useState<FrontendSettings>(visualSettings);
  const [visualStatus, setVisualStatus] = useState<string | null>(null);

  // Plain DNS state
  const [plainDnsEnabled, setPlainDnsEnabled] = useState(true);
  const [dnsListenAddress, setDnsListenAddress] = useState('::');
  const [dnsPort, setDnsPort] = useState('53');
  const [plainSaving, setPlainSaving] = useState(false);
  const [plainStatus, setPlainStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // DoT state
  const [dotEnabled, setDotEnabled] = useState(true);
  const [dotPort, setDotPort] = useState('853');
  const [dotSaving, setDotSaving] = useState(false);
  const [dotStatus, setDotStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // DoQ state
  const [doqEnabled, setDoqEnabled] = useState(true);
  const [doqPort, setDoqPort] = useState('853');
  const [doqSaving, setDoqSaving] = useState(false);
  const [doqStatus, setDoqStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // DoH state
  const [dohEnabled, setDohEnabled] = useState(true);
  const [dohSaving, setDohSaving] = useState(false);
  const [dohStatus, setDohStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // Logging state
  const [queryLogging, setQueryLogging] = useState(true);
  const [consoleQueryLogging, setConsoleQueryLogging] = useState(false);
  const [dnsLogBufferSize, setDnsLogBufferSize] = useState('32768');
  const [systemLogBufferSize, setSystemLogBufferSize] = useState('32768');
  const [loggingSaving, setLoggingSaving] = useState(false);
  const [loggingStatus, setLoggingStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // Runtime metrics state
  const [metricsEnabled, setMetricsEnabled] = useState(true);
  const [metricsSaving, setMetricsSaving] = useState(false);
  const [metricsStatus, setMetricsStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // GeoIP MMDB URL state
  const DEFAULT_GEOIP_URL = 'https://github.com/perdub/Merged-IP-Data/releases/latest/download/Merged-IP.mmdb';
  const [geoIpUrl, setGeoIpUrl] = useState(DEFAULT_GEOIP_URL);
  const [geoIpSaving, setGeoIpSaving] = useState(false);
  const [geoIpStatus, setGeoIpStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // Pipeline versioning & retention state
  const [versionRetentionDays, setVersionRetentionDays] = useState('30');
  const [versionMaxCount, setVersionMaxCount] = useState('50');
  const [liveVersionDebounceSec, setLiveVersionDebounceSec] = useState('30');
  const [versioningSaving, setVersioningSaving] = useState(false);
  const [versioningStatus, setVersioningStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // Admin password change state
  const [currentPassword, setCurrentPassword] = useState('');
  const [newPassword, setNewPassword] = useState('');
  const [confirmNewPassword, setConfirmNewPassword] = useState('');
  const [pwSaving, setPwSaving] = useState(false);
  const [pwStatus, setPwStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // System restart & database reset state
  const [restartingHost, setRestartingHost] = useState(false);
  const [confirmReset, setConfirmReset] = useState(false);
  const [resetting, setResetting] = useState(false);
  const [resetError, setResetError] = useState<string | null>(null);
  const [reloadCountdown, setReloadCountdown] = useState<number | null>(null);

  // ACME account email state
  const [acmeEmail, setAcmeEmail] = useState('');
  const [acmeEmailSaving, setAcmeEmailSaving] = useState(false);
  const [acmeEmailStatus, setAcmeEmailStatus] = useState<{ ok: boolean; text: string } | null>(null);

  useEffect(() => {
    void (async () => {
      try {
        const overview = await api.getCertificates();
        if (overview.acme?.email) setAcmeEmail(overview.acme.email);
      } catch {
        // ignore if certificates endpoint unavailable
      }
    })();
  }, []);

  useEffect(() => {
    if (reloadCountdown === null) return;
    if (reloadCountdown <= 0) {
      window.location.href = '/';
      return;
    }
    const timer = window.setTimeout(() => {
      setReloadCountdown((prev) => (prev === null ? null : prev - 1));
    }, 1000);
    return () => window.clearTimeout(timer);
  }, [reloadCountdown]);

  useEffect(() => {
    setVisualDraft(visualSettings);
    setThemeDraft(visualSettings.accentTheme);
    setCustomColorDraft(visualSettings.customAccentColor);
  }, [visualSettings]);

  useEffect(() => {
    const map = getSettingMap(serverSettings);

    const hasPlain = map.has('dns_plain_enabled');
    setPlainDnsEnabled(
      hasPlain
        ? readBool(map, 'dns_plain_enabled', true)
        : readBool(map, 'dns_udp_enabled', true) || readBool(map, 'dns_tcp_enabled', true),
    );
    setDnsListenAddress(readStr(map, 'dns_listen_address', '::'));
    setDnsPort(readStr(map, 'dns_port', '53'));
    setDotEnabled(readBool(map, 'dns_dot_enabled', true));
    setDotPort(readStr(map, 'dns_dot_port', '853'));
    setDoqEnabled(readBool(map, 'dns_doq_enabled', true));
    setDoqPort(readStr(map, 'dns_doq_port', '853'));

    setDohEnabled(readBool(map, 'doh_enabled', true));
    setQueryLogging(readBool(map, 'dns_query_logging', true));
    setConsoleQueryLogging(readBool(map, 'dns_console_query_logging', false));
    setDnsLogBufferSize(readStr(map, 'dns_query_log_buffer_size', '32768'));
    setSystemLogBufferSize(readStr(map, 'system_log_buffer_size', '32768'));
    setMetricsEnabled(readBool(map, 'metrics_enabled', true));
    setGeoIpUrl(readStr(map, 'geoip_mmdb_url', DEFAULT_GEOIP_URL));
    setVersionRetentionDays(readStr(map, 'pipeline_version_retention_days', '30'));
    setVersionMaxCount(readStr(map, 'pipeline_version_max_count', '50'));
    setLiveVersionDebounceSec(readStr(map, 'pipeline_live_version_debounce_seconds', '30'));
  }, [serverSettings]);

  const matchingSectionIds = useMemo(() => {
    const q = search.trim().toLowerCase();
    if (!q) return new Set(SECTIONS.map((s) => s.id));
    return new Set(
      SECTIONS.filter(
        (s) =>
          s.title.toLowerCase().includes(q) ||
          s.group.toLowerCase().includes(q) ||
          s.keywords.toLowerCase().includes(q),
      ).map((s) => s.id),
    );
  }, [search]);

  const handleScroll = () => {
    const container = scrollContainerRef.current;
    if (!container) return;
    const containerTop = container.getBoundingClientRect().top;

    let closestId = activeSection;
    let closestDistance = Number.POSITIVE_INFINITY;

    for (const section of SECTIONS) {
      if (!matchingSectionIds.has(section.id)) continue;
      const el = sectionRefs.current[section.id];
      if (!el) continue;
      const dist = Math.abs(el.getBoundingClientRect().top - containerTop - 24);
      if (dist < closestDistance) {
        closestDistance = dist;
        closestId = section.id;
      }
    }

    if (closestId !== activeSection) {
      setActiveSection(closestId);
    }
  };

  const scrollToSection = (id: string) => {
    setActiveSection(id);
    const el = sectionRefs.current[id];
    if (el) {
      el.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
  };

  const applyAndPersistTheme = async (themeId: AccentThemeId, customColor: string) => {
    setThemeDraft(themeId);
    setCustomColorDraft(customColor);
    const next: FrontendSettings = {
      ...visualSettings,
      accentTheme: themeId,
      customAccentColor: customColor,
    };
    onChangeVisual(next);
    const label = themeId === 'custom' ? `Custom (${customColor})` : ACCENT_THEMES[themeId].label;
    setThemeStatus(`Applied '${label}'.`);
  };

  const handleSaveVisual = () => {
    onChangeVisual({
      ...visualDraft,
      accentTheme: themeDraft,
      customAccentColor: customColorDraft,
    });
    setVisualStatus('Saved.');
  };

  const handleSavePlainDns = async () => {
    setPlainSaving(true);
    setPlainStatus(null);
    try {
      await Promise.all([
        api.setServerSetting('dns_plain_enabled', String(plainDnsEnabled)),
        api.setServerSetting('dns_listen_address', dnsListenAddress.trim() || '::'),
        api.setServerSetting('dns_port', dnsPort.trim() || '53'),
      ]);
      await api.reloadDns();
      setPlainStatus({ ok: true, text: 'Plain DNS configuration saved and applied.' });
      await onServerSettingsChanged();
    } catch (err) {
      setPlainStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save Plain DNS configuration.',
      });
    } finally {
      setPlainSaving(false);
    }
  };

  const handleSaveDot = async () => {
    setDotSaving(true);
    setDotStatus(null);
    try {
      await Promise.all([
        api.setServerSetting('dns_dot_enabled', String(dotEnabled)),
        api.setServerSetting('dns_dot_port', dotPort.trim() || '853'),
      ]);
      await api.reloadDns();
      setDotStatus({ ok: true, text: 'DoT configuration saved and applied.' });
      await onServerSettingsChanged();
    } catch (err) {
      setDotStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save DoT configuration.',
      });
    } finally {
      setDotSaving(false);
    }
  };

  const handleSaveDoq = async () => {
    setDoqSaving(true);
    setDoqStatus(null);
    try {
      await Promise.all([
        api.setServerSetting('dns_doq_enabled', String(doqEnabled)),
        api.setServerSetting('dns_doq_port', doqPort.trim() || '853'),
      ]);
      await api.reloadDns();
      setDoqStatus({ ok: true, text: 'DoQ configuration saved and applied.' });
      await onServerSettingsChanged();
    } catch (err) {
      setDoqStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save DoQ configuration.',
      });
    } finally {
      setDoqSaving(false);
    }
  };

  const handleSaveDoh = async () => {
    setDohSaving(true);
    setDohStatus(null);
    try {
      await api.setServerSetting('doh_enabled', String(dohEnabled));
      await api.reloadDns();
      setDohStatus({ ok: true, text: 'DoH configuration saved and applied.' });
      await onServerSettingsChanged();
    } catch (err) {
      setDohStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save DoH configuration.',
      });
    } finally {
      setDohSaving(false);
    }
  };

  const handleSaveLogging = async () => {
    setLoggingSaving(true);
    setLoggingStatus(null);
    try {
      const dnsBuf = String(Math.min(262144, Math.max(512, Number.parseInt(dnsLogBufferSize, 10) || 32768)));
      const sysBuf = String(Math.min(262144, Math.max(512, Number.parseInt(systemLogBufferSize, 10) || 32768)));
      await Promise.all([
        api.setServerSetting('dns_query_logging', String(queryLogging)),
        api.setServerSetting('dns_console_query_logging', String(consoleQueryLogging)),
        api.setServerSetting('dns_query_log_buffer_size', dnsBuf),
        api.setServerSetting('system_log_buffer_size', sysBuf),
      ]);
      setDnsLogBufferSize(dnsBuf);
      setSystemLogBufferSize(sysBuf);
      await api.reloadDns();
      setLoggingStatus({ ok: true, text: 'DNS logging & buffer sizes saved and applied.' });
      await onServerSettingsChanged();
    } catch (err) {
      setLoggingStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save logging configuration.',
      });
    } finally {
      setLoggingSaving(false);
    }
  };

  const handleSaveMetrics = async () => {
    setMetricsSaving(true);
    setMetricsStatus(null);
    try {
      await api.setServerSetting('metrics_enabled', String(metricsEnabled));
      setMetricsStatus({
        ok: true,
        text: metricsEnabled
          ? 'Runtime metrics & counters enabled.'
          : 'Runtime metrics & counters disabled.',
      });
      await onServerSettingsChanged();
    } catch (err) {
      setMetricsStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save metrics setting.',
      });
    } finally {
      setMetricsSaving(false);
    }
  };

  const handleSaveGeoIpUrl = async () => {
    setGeoIpSaving(true);
    setGeoIpStatus(null);
    try {
      const value = geoIpUrl.trim() || DEFAULT_GEOIP_URL;
      await api.setServerSetting('geoip_mmdb_url', value);
      setGeoIpUrl(value);
      setGeoIpStatus({
        ok: true,
        text: 'GeoIP database URL saved. Checked daily via SHA-256 / ETag.',
      });
      await onServerSettingsChanged();
    } catch (err) {
      setGeoIpStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save GeoIP URL.',
      });
    } finally {
      setGeoIpSaving(false);
    }
  };

  const handleSaveVersioning = async () => {
    setVersioningSaving(true);
    setVersioningStatus(null);
    try {
      const days = String(Math.max(0, Number.parseInt(versionRetentionDays, 10) || 0));
      const maxCount = String(Math.max(0, Number.parseInt(versionMaxCount, 10) || 0));
      const debounce = String(Math.max(0, Number.parseInt(liveVersionDebounceSec, 10) || 0));
      await Promise.all([
        api.setServerSetting('pipeline_version_retention_days', days),
        api.setServerSetting('pipeline_version_max_count', maxCount),
        api.setServerSetting('pipeline_live_version_debounce_seconds', debounce),
      ]);
      setVersionRetentionDays(days);
      setVersionMaxCount(maxCount);
      setLiveVersionDebounceSec(debounce);
      setVersioningStatus({
        ok: true,
        text: 'Pipeline versioning & retention settings saved.',
      });
      await onServerSettingsChanged();
    } catch (err) {
      setVersioningStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save versioning settings.',
      });
    } finally {
      setVersioningSaving(false);
    }
  };

  const handleChangePassword = async () => {
    setPwStatus(null);
    if (!currentPassword) {
      setPwStatus({ ok: false, text: 'Enter the current password.' });
      return;
    }
    if (newPassword.length < 6) {
      setPwStatus({ ok: false, text: 'New password must be at least 6 characters.' });
      return;
    }
    if (newPassword !== confirmNewPassword) {
      setPwStatus({ ok: false, text: 'New passwords do not match.' });
      return;
    }

    setPwSaving(true);
    try {
      await api.changePassword(currentPassword, newPassword);
      setCurrentPassword('');
      setNewPassword('');
      setConfirmNewPassword('');
      setPwStatus({ ok: true, text: 'Administrator password updated.' });
    } catch (err) {
      setPwStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to change password.',
      });
    } finally {
      setPwSaving(false);
    }
  };

  const handleSaveAcmeEmail = async () => {
    setAcmeEmailSaving(true);
    setAcmeEmailStatus(null);
    try {
      const overview = await api.getCertificates();
      const acme = overview.acme;
      await api.saveAcmeConfig({
        enabled: acme.enabled,
        environment: acme.environment,
        challengeType: acme.challengeType,
        email: acmeEmail.trim() || null,
        targetMode: acme.targetMode,
        manualIdentifiers: acme.manualIdentifiers,
      });
      setAcmeEmailStatus({ ok: true, text: 'ACME email saved.' });
    } catch (err) {
      setAcmeEmailStatus({ ok: false, text: err instanceof Error ? err.message : 'Failed to save ACME email.' });
    } finally {
      setAcmeEmailSaving(false);
    }
  };

  const handleRestartOnly = async () => {
    setRestartingHost(true);
    setResetError(null);
    try {
      await onRestartHost();
      setReloadCountdown(5);
    } catch (err) {
      setResetError(err instanceof Error ? err.message : 'Failed to restart host.');
      setRestartingHost(false);
    }
  };

  const handleResetAll = async () => {
    setResetting(true);
    setResetError(null);
    try {
      await onResetDatabase();
      setReloadCountdown(5);
    } catch (err) {
      setResetError(err instanceof Error ? err.message : 'Failed to reset database.');
      setResetting(false);
    }
  };

  const showSection = (id: string) => matchingSectionIds.has(id);

  return (
    <div className="flex min-h-0 flex-1 flex-col bg-[#1e1e1e] lg:flex-row">
      {/* Mobile / tablet quick search & collapsible topic jump */}
      <div className="shrink-0 border-b border-[#2a2a2a] bg-[#181818] px-4 py-2 lg:hidden">
        <div className="flex items-center gap-2">
          <div className="flex flex-1 items-center gap-2 rounded border border-[#363636] bg-[#1e1e1e] px-2.5 py-1 focus-within:border-[var(--accent)]">
            <Search className="h-3.5 w-3.5 shrink-0 text-zinc-400" />
            <input
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Search settings..."
              className="w-full bg-transparent text-xs text-white placeholder-zinc-500 focus:outline-none"
            />
          </div>
          <button
            type="button"
            onClick={() => setMobileNavOpen((v) => !v)}
            className="shrink-0 rounded border border-[#363636] bg-[#1e1e1e] px-2.5 py-1 text-xs text-zinc-300"
          >
            {mobileNavOpen ? 'Hide menu' : 'Sections'}
          </button>
        </div>
        {mobileNavOpen && (
          <div className="mt-2 flex flex-wrap gap-1.5 border-t border-[#2a2a2a] pt-2">
            {SECTIONS.filter((s) => matchingSectionIds.has(s.id)).map((item) => (
              <button
                key={item.id}
                type="button"
                onClick={() => {
                  scrollToSection(item.id);
                  setMobileNavOpen(false);
                }}
                className={`rounded border px-2 py-1 text-[11px] ${
                  activeSection === item.id
                    ? 'border-[var(--accent)] bg-[var(--accent)]/20 text-white'
                    : 'border-[#363636] bg-[#1e1e1e] text-zinc-300'
                }`}
              >
                {item.title}
              </button>
            ))}
          </div>
        )}
      </div>

      <main
        ref={scrollContainerRef}
        onScroll={handleScroll}
        className="min-w-0 flex-1 overflow-y-auto px-6 py-6"
      >
        <div className="mx-auto max-w-2xl space-y-8">
          {/* 1. Color Theme */}
          {showSection('appearance') && (
            <section
              ref={(el) => {
                sectionRefs.current.appearance = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">Color theme</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Choose the accent color used for active menu items, buttons, and highlights across the interface.
              </p>

              <div className="mt-5 flex flex-wrap gap-2">
                {(
                  Object.keys(ACCENT_THEMES) as Exclude<AccentThemeId, 'custom'>[]
                ).map((id) => {
                  const meta = ACCENT_THEMES[id];
                  const active = themeDraft === id;
                  return (
                    <button
                      key={id}
                      type="button"
                      onClick={() => void applyAndPersistTheme(id, customColorDraft)}
                      className={`inline-flex items-center gap-2 rounded border px-3 py-1.5 text-xs font-medium transition ${
                        active
                          ? 'border-[var(--accent)] bg-[var(--accent)] text-[var(--accent-fg)]'
                          : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-300 hover:border-[var(--accent)] hover:text-white'
                      }`}
                    >
                      <span
                        className="h-3 w-3 rounded-full border border-black/30"
                        style={{ backgroundColor: meta.color }}
                      />
                      <span>{meta.label}</span>
                    </button>
                  );
                })}
              </div>

              <div className="mt-4 flex flex-wrap items-center gap-2.5 border-t border-[#2a2a2a] pt-4">
                <span className="text-xs text-zinc-400">Custom accent:</span>
                <input
                  type="color"
                  value={customColorDraft}
                  onChange={(e) => void applyAndPersistTheme('custom', e.target.value)}
                  className="h-7 w-9 cursor-pointer rounded border border-[#363636] bg-[#1e1e1e] p-0.5"
                />
                <input
                  type="text"
                  value={customColorDraft}
                  onChange={(e) => {
                    const next = e.target.value;
                    setCustomColorDraft(next);
                    if (/^#[0-9a-fA-F]{6}$/.test(next)) {
                      void applyAndPersistTheme('custom', next);
                    }
                  }}
                  className="w-24 rounded border border-[#363636] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                />
                <button
                  type="button"
                  onClick={() => void applyAndPersistTheme('custom', customColorDraft)}
                  className={`rounded border px-2.5 py-1 text-xs transition ${
                    themeDraft === 'custom'
                      ? 'border-[var(--accent)] bg-[var(--accent)] font-medium text-[var(--accent-fg)]'
                      : 'border-[#3c3c3c] text-zinc-300 hover:border-[var(--accent)] hover:text-white'
                  }`}
                >
                  Apply custom
                </button>
              </div>

              {themeStatus && (
                <div className="mt-3 text-xs text-zinc-400">{themeStatus}</div>
              )}
            </section>
          )}

          {/* 2. Pipeline visual settings + live preview */}
          {showSection('pipeline-visual') && (
            <section
              ref={(el) => {
                sectionRefs.current['pipeline-visual'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">Pipeline visual settings</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Configure how links and animations render in the DNS pipeline editor.
              </p>

              <div className="mt-5 space-y-5">
                <div>
                  <div className="mb-2 text-xs font-medium text-zinc-200">Live preview</div>
                  <PipelineVisualPreview
                    edgeType={visualDraft.edgeType}
                    animatedEdges={visualDraft.animatedEdges}
                    edgeColor={visualDraft.edgeColor}
                  />
                </div>

                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={visualDraft.animatedEdges}
                    onChange={(e) =>
                      setVisualDraft((prev) => ({
                        ...prev,
                        animatedEdges: e.target.checked,
                      }))
                    }
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                  />
                  <div>
                    <div className="text-xs font-medium text-zinc-200">
                      Animated dashed edges
                    </div>
                    <div className="mt-0.5 text-xs text-zinc-400">
                      Show moving dashed flow lines. Disable for solid lines without dashes.
                    </div>
                  </div>
                </label>

                <div>
                  <label className="block text-xs font-medium text-zinc-200">Edge style</label>
                  <p className="mt-0.5 text-xs text-zinc-400">
                    Line geometry used to draw links between pipeline nodes.
                  </p>
                  <select
                    value={visualDraft.edgeType}
                    onChange={(e) =>
                      setVisualDraft((prev) => ({
                        ...prev,
                        edgeType: e.target.value as EdgeKind,
                      }))
                    }
                    className="mt-2 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  >
                    {EDGE_OPTIONS.map((opt) => (
                      <option key={opt.value} value={opt.value}>
                        {opt.label}
                      </option>
                    ))}
                  </select>
                </div>

                <div>
                  <label className="block text-xs font-medium text-zinc-200">Edge color</label>
                  <p className="mt-0.5 text-xs text-zinc-400">
                    Color of connection lines and direction arrows in the graph.
                  </p>
                  <div className="mt-2 flex flex-wrap items-center gap-2">
                    <input
                      type="color"
                      value={visualDraft.edgeColor}
                      onChange={(e) =>
                        setVisualDraft((prev) => ({ ...prev, edgeColor: e.target.value }))
                      }
                      className="h-8 w-10 cursor-pointer rounded border border-[#363636] bg-[#1e1e1e] p-0.5"
                    />
                    <input
                      type="text"
                      value={visualDraft.edgeColor}
                      onChange={(e) =>
                        setVisualDraft((prev) => ({ ...prev, edgeColor: e.target.value }))
                      }
                      className="w-28 rounded border border-[#363636] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                    {['#a1a1aa', '#ffffff', '#68b67b', '#3b82f6', '#f59e0b', '#f43f5e'].map(
                      (preset) => (
                        <button
                          key={preset}
                          type="button"
                          onClick={() =>
                            setVisualDraft((prev) => ({ ...prev, edgeColor: preset }))
                          }
                          title={preset}
                          className={`h-6 w-6 rounded border transition ${
                            visualDraft.edgeColor.toLowerCase() === preset
                              ? 'border-white ring-1 ring-white'
                              : 'border-[#363636]'
                          }`}
                          style={{ backgroundColor: preset }}
                        />
                      ),
                    )}
                  </div>
                </div>

                <div className="flex items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={handleSaveVisual}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)]"
                  >
                    Save
                  </button>
                  {visualStatus && (
                    <span className="text-xs text-zinc-400">{visualStatus}</span>
                  )}
                </div>
              </div>
            </section>
          )}

          {/* 3. Plain DNS */}
          {showSection('dns-plain') && (
            <section
              ref={(el) => {
                sectionRefs.current['dns-plain'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">Plain DNS (UDP &amp; TCP)</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Configure standard unencrypted DNS listeners and shared bind IP address.
              </p>

              <div className="mt-5 space-y-5">
                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={plainDnsEnabled}
                    onChange={(e) => setPlainDnsEnabled(e.target.checked)}
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                  />
                  <div>
                    <div className="text-xs font-medium text-zinc-200">
                      Enable plain DNS transport
                    </div>
                    <div className="mt-0.5 text-xs text-zinc-400">
                      Accept standard unencrypted DNS queries over both UDP and TCP.
                    </div>
                  </div>
                </label>

                <div>
                  <label className="block text-xs font-medium text-zinc-200">Listen address</label>
                  <p className="mt-0.5 text-xs text-zinc-400">
                    IP address to bind Plain DNS, DoT, and DoQ listeners on (use <code className="text-zinc-200">::</code> for dual-stack IPv4 + IPv6).
                  </p>
                  <input
                    type="text"
                    value={dnsListenAddress}
                    onChange={(e) => setDnsListenAddress(e.target.value)}
                    className="mt-2 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                  <div className="mt-2 flex flex-wrap gap-1.5">
                    <button
                      type="button"
                      onClick={() => setDnsListenAddress('::')}
                      className={`rounded border px-2 py-1 font-mono text-[11px] transition ${
                        dnsListenAddress.trim() === '::'
                          ? 'border-[var(--accent)] bg-[var(--accent)]/15 text-white'
                          : 'border-[#333] bg-[#181818] text-zinc-300 hover:border-zinc-500'
                      }`}
                    >
                      :: (Dual-stack)
                    </button>
                    <button
                      type="button"
                      onClick={() => setDnsListenAddress('0.0.0.0')}
                      className={`rounded border px-2 py-1 font-mono text-[11px] transition ${
                        dnsListenAddress.trim() === '0.0.0.0'
                          ? 'border-[var(--accent)] bg-[var(--accent)]/15 text-white'
                          : 'border-[#333] bg-[#181818] text-zinc-300 hover:border-zinc-500'
                      }`}
                    >
                      0.0.0.0 (IPv4 only)
                    </button>
                  </div>
                </div>

                <div>
                  <label className="block text-xs font-medium text-zinc-200">Plain DNS port</label>
                  <p className="mt-0.5 text-xs text-zinc-400">
                    Port number for UDP/TCP DNS traffic (default is 53).
                  </p>
                  <input
                    type="number"
                    value={dnsPort}
                    onChange={(e) => setDnsPort(e.target.value)}
                    className="mt-2 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <div className="flex items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={() => void handleSavePlainDns()}
                    disabled={plainSaving}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    {plainSaving ? 'Saving...' : 'Save Plain DNS'}
                  </button>
                  {plainStatus && (
                    <span className={`text-xs ${plainStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                      {plainStatus.text}
                    </span>
                  )}
                </div>
              </div>
            </section>
          )}

          {/* 4. DNS-over-TLS (DoT) */}
          {showSection('dns-dot') && (
            <section
              ref={(el) => {
                sectionRefs.current['dns-dot'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">DNS-over-TLS (DoT)</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Encrypted DNS over TLS using SNI certificates from the certificate store.
              </p>

              <div className="mt-5 space-y-5">
                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={dotEnabled}
                    onChange={(e) => setDotEnabled(e.target.checked)}
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                  />
                  <div>
                    <div className="text-xs font-medium text-zinc-200">
                      Enable DNS-over-TLS (DoT)
                    </div>
                    <div className="mt-0.5 text-xs text-zinc-400">
                      Listen for encrypted DNS queries over TCP + TLS.
                    </div>
                  </div>
                </label>

                <div>
                  <label className="block text-xs font-medium text-zinc-200">DoT TCP port</label>
                  <p className="mt-0.5 text-xs text-zinc-400">
                    TCP port for DNS-over-TLS (RFC 7858 default is 853).
                  </p>
                  <input
                    type="number"
                    value={dotPort}
                    onChange={(e) => setDotPort(e.target.value)}
                    className="mt-2 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <div className="flex items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={() => void handleSaveDot()}
                    disabled={dotSaving}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    {dotSaving ? 'Saving...' : 'Save DoT'}
                  </button>
                  {dotStatus && (
                    <span className={`text-xs ${dotStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                      {dotStatus.text}
                    </span>
                  )}
                </div>
              </div>
            </section>
          )}

          {/* 5. DNS-over-QUIC (DoQ) */}
          {showSection('dns-doq') && (
            <section
              ref={(el) => {
                sectionRefs.current['dns-doq'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">DNS-over-QUIC (DoQ)</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Encrypted DNS over dedicated QUIC connections using SNI certificates.
              </p>

              <div className="mt-5 space-y-5">
                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={doqEnabled}
                    onChange={(e) => setDoqEnabled(e.target.checked)}
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                  />
                  <div>
                    <div className="text-xs font-medium text-zinc-200">
                      Enable DNS-over-QUIC (DoQ)
                    </div>
                    <div className="mt-0.5 text-xs text-zinc-400">
                      Listen for encrypted DNS queries over UDP + QUIC.
                    </div>
                  </div>
                </label>

                <div>
                  <label className="block text-xs font-medium text-zinc-200">DoQ UDP port</label>
                  <p className="mt-0.5 text-xs text-zinc-400">
                    UDP port for DNS-over-QUIC (RFC 9250 default is 853).
                  </p>
                  <input
                    type="number"
                    value={doqPort}
                    onChange={(e) => setDoqPort(e.target.value)}
                    className="mt-2 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <div className="flex items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={() => void handleSaveDoq()}
                    disabled={doqSaving}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    {doqSaving ? 'Saving...' : 'Save DoQ'}
                  </button>
                  {doqStatus && (
                    <span className={`text-xs ${doqStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                      {doqStatus.text}
                    </span>
                  )}
                </div>
              </div>
            </section>
          )}

          {/* 6. DNS-over-HTTPS (DoH) */}
          {showSection('dns-doh') && (
            <section
              ref={(el) => {
                sectionRefs.current['dns-doh'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">DNS-over-HTTPS (DoH)</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Serve encrypted DNS queries over HTTPS (HTTP/1.1, HTTP/2, HTTP/3).
              </p>

              <div className="mt-5 space-y-5">
                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={dohEnabled}
                    onChange={(e) => setDohEnabled(e.target.checked)}
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                  />
                  <div>
                    <div className="text-xs font-medium text-zinc-200">Enable DNS-over-HTTPS</div>
                    <div className="mt-0.5 text-xs text-zinc-400">
                      Expose public DoH endpoint on <code className="text-zinc-300">/dns-query</code>.
                    </div>
                  </div>
                </label>

                <div className="flex items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={() => void handleSaveDoh()}
                    disabled={dohSaving}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    {dohSaving ? 'Saving...' : 'Save DoH'}
                  </button>
                  {dohStatus && (
                    <span className={`text-xs ${dohStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                      {dohStatus.text}
                    </span>
                  )}
                </div>
              </div>
            </section>
          )}

          {/* 7. DNS Logging */}
          {showSection('dns-logging') && (
            <section
              ref={(el) => {
                sectionRefs.current['dns-logging'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">DNS logging</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Choose whether DNS queries go to the structured Query Log or also echo to console/system logs.
              </p>

              <div className="mt-5 space-y-4">
                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={queryLogging}
                    onChange={(e) => setQueryLogging(e.target.checked)}
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                  />
                  <div>
                    <div className="text-xs font-medium text-zinc-200">Record structured DNS Query Log</div>
                    <div className="mt-0.5 text-xs text-zinc-400">
                      Capture domain, client, status, answers, and latency on the <code className="text-zinc-300">/querylog</code> page.
                    </div>
                  </div>
                </label>

                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={consoleQueryLogging}
                    onChange={(e) => setConsoleQueryLogging(e.target.checked)}
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                  />
                  <div>
                    <div className="text-xs font-medium text-zinc-200">Echo DNS queries to console &amp; /logs</div>
                    <div className="mt-0.5 text-xs text-zinc-400">
                      Keep disabled to avoid flooding stdout and application logs under normal DNS traffic.
                    </div>
                  </div>
                </label>

                <div className="grid gap-4 pt-1 sm:grid-cols-2">
                  <label className="block space-y-1">
                    <span className="text-xs font-medium text-zinc-200">DNS Query Log buffer (entries)</span>
                    <input
                      type="number"
                      min={512}
                      max={262144}
                      value={dnsLogBufferSize}
                      onChange={(e) => setDnsLogBufferSize(e.target.value)}
                      className="w-full rounded border border-[#333] bg-[#141414] px-3 py-1.5 font-mono text-xs text-zinc-100 focus:border-[var(--accent)] focus:outline-none"
                    />
                    <span className="block text-[10px] text-zinc-500">512 – 262,144 (default 32,768)</span>
                  </label>
                  <label className="block space-y-1">
                    <span className="text-xs font-medium text-zinc-200">System Log buffer (entries)</span>
                    <input
                      type="number"
                      min={512}
                      max={262144}
                      value={systemLogBufferSize}
                      onChange={(e) => setSystemLogBufferSize(e.target.value)}
                      className="w-full rounded border border-[#333] bg-[#141414] px-3 py-1.5 font-mono text-xs text-zinc-100 focus:border-[var(--accent)] focus:outline-none"
                    />
                    <span className="block text-[10px] text-zinc-500">512 – 262,144 (default 32,768)</span>
                  </label>
                </div>

                <div className="flex items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={() => void handleSaveLogging()}
                    disabled={loggingSaving}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    {loggingSaving ? 'Saving...' : 'Save logging'}
                  </button>
                  {loggingStatus && (
                    <span className={`text-xs ${loggingStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                      {loggingStatus.text}
                    </span>
                  )}
                </div>
              </div>
            </section>
          )}

          {/* 7b. Metrics & Telemetry */}
          {showSection('metrics-telemetry') && (
            <section
              ref={(el) => {
                sectionRefs.current['metrics-telemetry'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">Metrics &amp; telemetry</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Enable or disable background CPU/memory sampling and per-query DNS/client counters at runtime without restarting.
              </p>

              <div className="mt-5 space-y-4">
                <label className="flex cursor-pointer items-start gap-3">
                  <input
                    type="checkbox"
                    checked={metricsEnabled}
                    onChange={(e) => setMetricsEnabled(e.target.checked)}
                    className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                  />
                  <div>
                    <div className="text-xs font-medium text-zinc-200">Collect runtime metrics &amp; query counters</div>
                    <div className="mt-0.5 text-xs text-zinc-400">
                      Populates the Overview charts and per-client query counts. Disable for maximum raw DNS throughput.
                    </div>
                  </div>
                </label>

                <div className="flex items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={() => void handleSaveMetrics()}
                    disabled={metricsSaving}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    {metricsSaving ? 'Saving...' : 'Save metrics'}
                  </button>
                  {metricsStatus && (
                    <span className={`text-xs ${metricsStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                      {metricsStatus.text}
                    </span>
                  )}
                </div>
              </div>
            </section>
          )}

          {/* GeoIP MMDB Source */}
          {showSection('metrics-telemetry') && (
            <section className="rounded border border-[#2a2a2a] p-6">
              <h2 className="text-base font-medium text-white">GeoIP database source</h2>
              <p className="mt-1 text-xs text-zinc-400">
                MMDB URL checked daily in the background using SHA-256 sidecar and HTTP ETag / Last-Modified headers so unchanged files are not re-downloaded.
              </p>

              <div className="mt-4 space-y-3">
                <label className="block space-y-1">
                  <span className="text-xs font-medium text-zinc-200">MMDB download URL</span>
                  <input
                    type="url"
                    value={geoIpUrl}
                    onChange={(e) => setGeoIpUrl(e.target.value)}
                    placeholder={DEFAULT_GEOIP_URL}
                    className="w-full rounded border border-[#333] bg-[#141414] px-3 py-1.5 font-mono text-xs text-zinc-100 focus:border-[var(--accent)] focus:outline-none"
                  />
                </label>

                <div className="flex items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={() => void handleSaveGeoIpUrl()}
                    disabled={geoIpSaving}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    {geoIpSaving ? 'Saving...' : 'Save GeoIP URL'}
                  </button>
                  {geoIpStatus && (
                    <span className={`text-xs ${geoIpStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                      {geoIpStatus.text}
                    </span>
                  )}
                </div>
              </div>
            </section>
          )}

          {/* Pipeline Versioning & Retention */}
          {showSection('metrics-telemetry') && (
            <section className="rounded border border-[#2a2a2a] p-6">
              <h2 className="text-base font-medium text-white">Pipeline versioning &amp; retention</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Snapshots are stored gzip-compressed as binary BLOBs. Live property toggles are coalesced into one version after the debounce delay. Active versions are never pruned.
              </p>

              <div className="mt-4 grid gap-4 sm:grid-cols-3">
                <label className="block space-y-1">
                  <span className="text-xs font-medium text-zinc-200">Retention (days)</span>
                  <input
                    type="number"
                    min={0}
                    value={versionRetentionDays}
                    onChange={(e) => setVersionRetentionDays(e.target.value)}
                    className="w-full rounded border border-[#333] bg-[#141414] px-3 py-1.5 font-mono text-xs text-zinc-100 focus:border-[var(--accent)] focus:outline-none"
                  />
                  <span className="block text-[10px] text-zinc-500">0 = keep forever</span>
                </label>

                <label className="block space-y-1">
                  <span className="text-xs font-medium text-zinc-200">Max versions / graph</span>
                  <input
                    type="number"
                    min={0}
                    value={versionMaxCount}
                    onChange={(e) => setVersionMaxCount(e.target.value)}
                    className="w-full rounded border border-[#333] bg-[#141414] px-3 py-1.5 font-mono text-xs text-zinc-100 focus:border-[var(--accent)] focus:outline-none"
                  />
                  <span className="block text-[10px] text-zinc-500">0 = unlimited</span>
                </label>

                <label className="block space-y-1">
                  <span className="text-xs font-medium text-zinc-200">Live snapshot debounce (s)</span>
                  <input
                    type="number"
                    min={0}
                    value={liveVersionDebounceSec}
                    onChange={(e) => setLiveVersionDebounceSec(e.target.value)}
                    className="w-full rounded border border-[#333] bg-[#141414] px-3 py-1.5 font-mono text-xs text-zinc-100 focus:border-[var(--accent)] focus:outline-none"
                  />
                  <span className="block text-[10px] text-zinc-500">0 = overwrite active only</span>
                </label>
              </div>

              <div className="mt-4 flex items-center gap-3">
                <button
                  type="button"
                  onClick={() => void handleSaveVersioning()}
                  disabled={versioningSaving}
                  className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                >
                  {versioningSaving ? 'Saving...' : 'Save versioning'}
                </button>
                {versioningStatus && (
                  <span className={`text-xs ${versioningStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                    {versioningStatus.text}
                  </span>
                )}
              </div>
            </section>
          )}

          {/* 8. Admin Password */}
          {showSection('security') && (
            <section
              ref={(el) => {
                sectionRefs.current.security = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">Administrator password</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Change the single administrator password (Argon2id). Existing sessions are revoked on change.
              </p>

              <div className="mt-5 space-y-4">
                <div>
                  <label className="block text-xs font-medium text-zinc-200">Current password</label>
                  <input
                    type="password"
                    autoComplete="current-password"
                    value={currentPassword}
                    onChange={(e) => setCurrentPassword(e.target.value)}
                    className="mt-1.5 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <div>
                  <label className="block text-xs font-medium text-zinc-200">New password</label>
                  <input
                    type="password"
                    autoComplete="new-password"
                    value={newPassword}
                    onChange={(e) => setNewPassword(e.target.value)}
                    className="mt-1.5 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <div>
                  <label className="block text-xs font-medium text-zinc-200">Confirm new password</label>
                  <input
                    type="password"
                    autoComplete="new-password"
                    value={confirmNewPassword}
                    onChange={(e) => setConfirmNewPassword(e.target.value)}
                    className="mt-1.5 w-full max-w-md rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <div className="flex items-center gap-3 pt-1">
                  <button
                    type="button"
                    onClick={() => void handleChangePassword()}
                    disabled={pwSaving}
                    className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    {pwSaving ? 'Updating...' : 'Update password'}
                  </button>
                  {pwStatus && (
                    <span className={`text-xs ${pwStatus.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                      {pwStatus.text}
                    </span>
                  )}
                </div>

                <div className="mt-5 border-t border-[#2a2a2a] pt-5">
                  <label className="block text-xs font-medium text-zinc-200">
                    ACME Account Email (optional)
                  </label>
                  <p className="mt-0.5 text-[11px] text-zinc-400">
                    Used for Let&apos;s Encrypt renewal notices and shared across the setup wizard and Certificates page.
                  </p>
                  <div className="mt-2 flex flex-wrap items-center gap-2.5">
                    <input
                      type="email"
                      value={acmeEmail}
                      onChange={(e) => {
                        setAcmeEmail(e.target.value);
                        setAcmeEmailStatus(null);
                      }}
                      placeholder="admin@example.com"
                      className="min-w-[240px] flex-1 rounded border border-[#363636] bg-[#1e1e1e] px-3 py-1.5 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
                    />
                    <button
                      type="button"
                      onClick={() => void handleSaveAcmeEmail()}
                      disabled={acmeEmailSaving}
                      className="rounded border border-[#363636] px-3.5 py-1.5 text-xs font-medium text-zinc-200 transition hover:border-[var(--accent)] hover:text-white disabled:opacity-50"
                    >
                      {acmeEmailSaving ? 'Saving...' : 'Save email'}
                    </button>
                    {acmeEmailStatus && (
                      <span className={`text-xs ${acmeEmailStatus.ok ? 'text-emerald-400' : 'text-red-400'}`}>
                        {acmeEmailStatus.text}
                      </span>
                    )}
                  </div>
                </div>
              </div>
            </section>
          )}

          {/* 9. Host & Database Reset */}
          {showSection('danger-zone') && (
            <section
              ref={(el) => {
                sectionRefs.current['danger-zone'] = el;
              }}
              className="rounded border border-[#2a2a2a] p-6"
            >
              <h2 className="text-base font-medium text-white">Host &amp; database reset</h2>
              <p className="mt-1 text-xs text-zinc-400">
                Restart the host application without losing data, or wipe the SQLite database
                completely and restart from scratch.
              </p>

              <div className="mt-5 flex flex-wrap items-center gap-3">
                <Link
                  to="/init"
                  className="rounded border border-[#363636] px-4 py-1.5 text-xs font-medium text-zinc-200 transition hover:border-[var(--accent)] hover:text-white"
                >
                  Open setup wizard (/init)
                </Link>

                <button
                  type="button"
                  onClick={() => void handleRestartOnly()}
                  disabled={restartingHost || resetting}
                  className="rounded border border-[#363636] px-4 py-1.5 text-xs font-medium text-zinc-200 transition hover:border-[var(--accent)] hover:text-white disabled:opacity-50"
                >
                  {restartingHost ? 'Restarting...' : 'Restart host'}
                </button>

                {!confirmReset ? (
                  <button
                    type="button"
                    onClick={() => setConfirmReset(true)}
                    disabled={restartingHost || resetting}
                    className="rounded border border-red-700/70 bg-red-950/40 px-4 py-1.5 text-xs font-medium text-red-200 transition hover:bg-red-900/50 disabled:opacity-50"
                  >
                    Reset database &amp; restart
                  </button>
                ) : (
                  <>
                    <button
                      type="button"
                      onClick={() => void handleResetAll()}
                      disabled={restartingHost || resetting}
                      className="rounded bg-red-600 px-4 py-1.5 text-xs font-medium text-white transition hover:bg-red-500 disabled:opacity-50"
                    >
                      {resetting ? 'Resetting...' : 'Confirm full wipe & restart'}
                    </button>
                    <button
                      type="button"
                      onClick={() => setConfirmReset(false)}
                      disabled={restartingHost || resetting}
                      className="btn-secondary px-3 py-1.5"
                    >
                      Cancel
                    </button>
                  </>
                )}

                {reloadCountdown !== null && (
                  <span className="text-xs font-medium text-amber-300">
                    Reloading in {reloadCountdown}s...
                  </span>
                )}
                {resetError && <span className="text-xs text-red-400">{resetError}</span>}
              </div>
            </section>
          )}

          {matchingSectionIds.size === 0 && (
            <div className="py-12 text-center text-xs text-zinc-500">
              No settings match &ldquo;{search}&rdquo;.
            </div>
          )}
        </div>
      </main>

      {/* Right search + topic scroll navigation */}
      <aside className="hidden w-64 shrink-0 flex-col border-l border-[#2a2a2a] p-4 lg:flex">
        <div className="flex items-center gap-2 rounded border border-[#363636] px-2.5 py-1.5 focus-within:border-[var(--accent)]">
          <Search className="h-3.5 w-3.5 shrink-0 text-zinc-400" />
          <input
            type="text"
            value={search}
            onChange={(e) => setSearch(e.target.value)}
            placeholder="Search settings..."
            className="w-full bg-transparent text-xs text-white placeholder-zinc-500 focus:outline-none"
          />
        </div>

        <div className="mt-5 space-y-4 overflow-y-auto">
          {(['Visual', 'Server'] as const).map((group) => {
            const items = SECTIONS.filter(
              (s) => s.group === group && matchingSectionIds.has(s.id),
            );
            if (items.length === 0) return null;

            return (
              <div key={group}>
                <div className="px-2 text-[11px] font-medium text-zinc-500">{group}</div>
                <div className="mt-1 space-y-0.5">
                  {items.map((item) => {
                    const active = activeSection === item.id;
                    return (
                      <button
                        key={item.id}
                        type="button"
                        onClick={() => scrollToSection(item.id)}
                        className={`block w-full border-l-2 px-2.5 py-1.5 text-left text-xs transition ${
                          active
                            ? 'border-[var(--accent)] text-white'
                            : 'border-transparent text-zinc-400 hover:border-zinc-600 hover:text-zinc-200'
                        }`}
                      >
                        {item.title}
                      </button>
                    );
                  })}
                </div>
              </div>
            );
          })}
        </div>
      </aside>
    </div>
  );
}
