import { useEffect, useMemo, useState, type FormEvent } from 'react';
import { useNavigate } from 'react-router-dom';
import {
  Activity,
  ArrowRight,
  Check,
  CheckCircle2,
  Code2,
  Copy,
  ExternalLink,
  Globe,
  Lock,
  Network,
  Radio,
  Server,
  Settings,
  Shield,
  ShieldCheck,
  Sparkles,
} from 'lucide-react';
import { DesktopSetupWizard } from '../components/DesktopSetupWizard';
import {
  api,
  type AuthStatus,
  type CertificatesOverview,
  type DesktopStatusDto,
  type ServerSetting,
  type ServiceStatus,
} from '../api/client';
import { buildIpLookupUrl } from '../utils/ipLookup';

interface SingupPageProps {
  authStatus: AuthStatus;
  serviceStatus: ServiceStatus | null;
  serverSettings: ServerSetting[];
  desktopStatus?: DesktopStatusDto | null;
  onDesktopSetupCompleted?: (next: DesktopStatusDto) => Promise<void>;
  onAuthenticated: (next: AuthStatus) => void;
  onRefreshAll: () => Promise<void>;
}

type WizardStep = 0 | 1 | 2 | 3 | 4;

export function SingupPage({
  authStatus,
  serviceStatus,
  serverSettings,
  desktopStatus = null,
  onDesktopSetupCompleted,
  onAuthenticated,
  onRefreshAll,
}: SingupPageProps) {
  if (authStatus.hostMode === 'desktop') {
    return (
      <DesktopSetupWizard
        desktopStatus={desktopStatus}
        onCompleted={async (next) => {
          if (onDesktopSetupCompleted) {
            await onDesktopSetupCompleted(next);
          } else {
            await onRefreshAll();
          }
        }}
      />
    );
  }
  const navigate = useNavigate();

  const initialStep: WizardStep =
    !authStatus.configured || !authStatus.authenticated ? 0 : 1;

  const [step, setStep] = useState<WizardStep>(initialStep);

  useEffect(() => {
    if (!authStatus.configured || !authStatus.authenticated) {
      setStep(0);
    } else if (step === 0) {
      setStep(1);
    }
  }, [authStatus.configured, authStatus.authenticated, step]);

  // Step 0: Admin auth
  const [password, setPassword] = useState('');
  const [confirmPassword, setConfirmPassword] = useState('');
  const [authSubmitting, setAuthSubmitting] = useState(false);
  const [authError, setAuthError] = useState<string | null>(null);

  // Step 1: Transports (dual-stack "::" by default)
  const [plainEnabled, setPlainEnabled] = useState(true);
  const [plainPort, setPlainPort] = useState('53');
  const [dotEnabled, setDotEnabled] = useState(true);
  const [dotPort, setDotPort] = useState('853');
  const [doqEnabled, setDoqEnabled] = useState(true);
  const [doqPort, setDoqPort] = useState('853');
  const [dohEnabled, setDohEnabled] = useState(true);
  const [listenAddress, setListenAddress] = useState('::');
  const [savingTransports, setSavingTransports] = useState(false);
  const [transportError, setTransportError] = useState<string | null>(null);
  const [transportDone, setTransportDone] = useState(false);

  // Step 2: Public IP cert + Domain for DoH/DoT/DoQ
  const [certOverview, setCertOverview] = useState<CertificatesOverview | null>(null);
  const [acmeEnvironment, setAcmeEnvironment] = useState<'production' | 'staging'>('production');
  const [acmeEmail, setAcmeEmail] = useState('');
  const [issuingIpCert, setIssuingIpCert] = useState(false);
  const [ipCertStatus, setIpCertStatus] = useState<{ ok: boolean; text: string } | null>(null);

  const [wantsDomain, setWantsDomain] = useState(true);
  const [dohDomain, setDohDomain] = useState('');
  const [includeWildcard, setIncludeWildcard] = useState(false);
  const [issuingDomainCert, setIssuingDomainCert] = useState(false);
  const [domainCertStatus, setDomainCertStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // Step 3: Authoritative DNS Zone (dynamic InterfaceA / InterfaceAAAA)
  const [hostAuthoritatively, setHostAuthoritatively] = useState(true);
  const [zoneInterface, setZoneInterface] = useState('auto');
  const [creatingZone, setCreatingZone] = useState(false);
  const [zoneStatus, setZoneStatus] = useState<{ ok: boolean; text: string } | null>(null);
  const [copiedKey, setCopiedKey] = useState<string | null>(null);

  // Step 4: Finish
  const [completing, setCompleting] = useState(false);

  useEffect(() => {
    if (!authStatus.configured || !authStatus.authenticated) return;
    const map = new Map(serverSettings.map((s) => [s.key, s.value ?? '']));
    if (map.has('dns_plain_enabled')) setPlainEnabled(map.get('dns_plain_enabled') !== 'false');
    if (map.has('dns_port')) setPlainPort(map.get('dns_port') || '53');
    if (map.has('dns_dot_enabled')) setDotEnabled(map.get('dns_dot_enabled') !== 'false');
    if (map.has('dns_dot_port')) setDotPort(map.get('dns_dot_port') || '853');
    if (map.has('dns_doq_enabled')) setDoqEnabled(map.get('dns_doq_enabled') !== 'false');
    if (map.has('dns_doq_port')) setDoqPort(map.get('dns_doq_port') || '853');
    if (map.has('doh_enabled')) setDohEnabled(map.get('doh_enabled') !== 'false');
    if (map.has('dns_listen_address')) setListenAddress(map.get('dns_listen_address') || '::');
  }, [authStatus.configured, authStatus.authenticated, serverSettings]);

  useEffect(() => {
    if (!authStatus.configured || !authStatus.authenticated) return;
    void (async () => {
      try {
        const overview = await api.getCertificates();
        setCertOverview(overview);
        if (overview.acme?.email) setAcmeEmail(overview.acme.email);
      } catch {
        // Ignore until certificates load
      }
    })();
  }, [authStatus.configured, authStatus.authenticated]);

  const interfaceOptions = useMemo(() => {
    return (serviceStatus?.interfaces ?? [])
      .filter((nic) => nic.category !== 'loopback')
      .map((nic) => {
        const ips = nic.addresses
          .filter((a) => a.scope !== 'link-local' && a.scope !== 'loopback')
          .map((a) => a.address);
        const hasV4 = nic.addresses.some((a) => a.family === 'IPv4' && a.scope !== 'link-local');
        const hasV6 = nic.addresses.some((a) => a.family === 'IPv6' && a.scope !== 'link-local');
        return {
          name: nic.name,
          category: nic.category,
          status: nic.status,
          hasV4,
          hasV6,
          ips,
        };
      });
  }, [serviceStatus]);

  const detectedIps = useMemo(() => {
    const publicIpv4: string[] = [];
    const publicIpv6: string[] = [];
    const allBindable: string[] = [];

    for (const nic of serviceStatus?.interfaces ?? []) {
      for (const addr of nic.addresses ?? []) {
        if (addr.scope === 'loopback' || addr.scope === 'link-local') continue;
        allBindable.push(addr.address);
        if (addr.scope === 'public') {
          if (addr.family === 'IPv4' && !publicIpv4.includes(addr.address)) publicIpv4.push(addr.address);
          if (addr.family === 'IPv6' && !publicIpv6.includes(addr.address)) publicIpv6.push(addr.address);
        }
      }
    }

    const acmePublic = certOverview?.detectedPublicIps ?? [];
    for (const ip of acmePublic) {
      if (ip.includes(':')) {
        if (!publicIpv6.includes(ip)) publicIpv6.push(ip);
      } else if (!publicIpv4.includes(ip)) {
        publicIpv4.push(ip);
      }
    }

    return {
      publicIpv4,
      publicIpv6,
      allPublic: [...publicIpv4, ...publicIpv6],
      allBindable: [...new Set(allBindable)],
      primaryIpv4: publicIpv4[0] ?? allBindable.find((x) => !x.includes(':')) ?? '',
      primaryIpv6: publicIpv6[0] ?? allBindable.find((x) => x.includes(':')) ?? '',
    };
  }, [serviceStatus, certOverview]);

  const selectedZoneNicCapabilities = useMemo(() => {
    if (zoneInterface === 'auto' || zoneInterface === 'public') {
      return {
        hasV4: Boolean(detectedIps.primaryIpv4) || interfaceOptions.some((n) => n.hasV4),
        hasV6: Boolean(detectedIps.primaryIpv6) || interfaceOptions.some((n) => n.hasV6),
      };
    }
    const found = interfaceOptions.find((n) => n.name === zoneInterface);
    return {
      hasV4: found?.hasV4 ?? true,
      hasV6: found?.hasV6 ?? false,
    };
  }, [zoneInterface, detectedIps.primaryIpv4, detectedIps.primaryIpv6, interfaceOptions]);

  const cleanDomain = useMemo(() => dohDomain.trim().replace(/\.+$/, '').toLowerCase(), [dohDomain]);

  const delegationNsHost = useMemo(() => {
    if (!cleanDomain) return 'ns1.dns-host.example.net';
    const labels = cleanDomain.split('.').filter(Boolean);
    if (labels.length >= 3) {
      return `ns.${labels.slice(1).join('.')}`;
    }
    return `ns1.infra.${cleanDomain.split('.').slice(-2).join('.')}`;
  }, [cleanDomain]);

  const zonePreviewRecords = useMemo(() => {
    const ifaceValue = zoneInterface.trim() || 'auto';
    const rows: Array<{
      name: string;
      type: 'InterfaceA' | 'InterfaceAAAA' | 'Txt' | 'Ns';
      value: string;
      ttl: number;
    }> = [
      { name: '@', type: 'Txt', value: 'mendako authoritative active', ttl: 60 },
      { name: '@', type: 'Ns', value: delegationNsHost, ttl: 3600 },
    ];

    if (selectedZoneNicCapabilities.hasV4 || !selectedZoneNicCapabilities.hasV6) {
      rows.push({ name: '@', type: 'InterfaceA', value: ifaceValue, ttl: 300 });
    }
    if (selectedZoneNicCapabilities.hasV6) {
      rows.push({ name: '@', type: 'InterfaceAAAA', value: ifaceValue, ttl: 300 });
    }
    if (includeWildcard) {
      if (selectedZoneNicCapabilities.hasV4 || !selectedZoneNicCapabilities.hasV6) {
        rows.push({ name: '*', type: 'InterfaceA', value: ifaceValue, ttl: 300 });
      }
      if (selectedZoneNicCapabilities.hasV6) {
        rows.push({ name: '*', type: 'InterfaceAAAA', value: ifaceValue, ttl: 300 });
      }
    }

    return rows;
  }, [zoneInterface, delegationNsHost, selectedZoneNicCapabilities, includeWildcard]);

  const copyText = async (key: string, text: string) => {
    try {
      await navigator.clipboard.writeText(text);
      setCopiedKey(key);
      window.setTimeout(() => setCopiedKey(null), 1500);
    } catch {
      // Ignore clipboard error
    }
  };

  const handleAuthSubmit = async (e: FormEvent) => {
    e.preventDefault();
    setAuthError(null);

    if (!authStatus.configured) {
      if (password.length < 6) {
        setAuthError('Password must be at least 6 characters.');
        return;
      }
      if (password !== confirmPassword) {
        setAuthError('Passwords do not match.');
        return;
      }
    } else if (!password) {
      setAuthError('Enter your administrator password.');
      return;
    }

    setAuthSubmitting(true);
    try {
      const next = authStatus.configured
        ? await api.login(password)
        : await api.setupPassword(password);
      onAuthenticated(next);
      await onRefreshAll();
      setStep(1);
    } catch (err) {
      setAuthError(err instanceof Error ? err.message : 'Authentication failed.');
    } finally {
      setAuthSubmitting(false);
    }
  };

  const handleSaveTransports = async () => {
    setSavingTransports(true);
    setTransportError(null);
    try {
      const normalizedBind = listenAddress.trim() || '::';
      await Promise.all([
        api.setServerSetting('dns_plain_enabled', String(plainEnabled)),
        api.setServerSetting('dns_listen_address', normalizedBind),
        api.setServerSetting('dns_port', plainPort.trim() || '53'),
        api.setServerSetting('dns_dot_enabled', String(dotEnabled)),
        api.setServerSetting('dns_dot_port', dotPort.trim() || '853'),
        api.setServerSetting('dns_doq_enabled', String(doqEnabled)),
        api.setServerSetting('dns_doq_port', doqPort.trim() || '853'),
        api.setServerSetting('doh_enabled', String(dohEnabled)),
        api.setServerSetting('dns_query_logging', 'true'),
        api.setServerSetting('dns_console_query_logging', 'false'),
      ]);
      await api.reloadDns();
      await onRefreshAll();
      setTransportDone(true);
      setStep(2);
    } catch (err) {
      setTransportError(err instanceof Error ? err.message : 'Failed to save transport configuration.');
    } finally {
      setSavingTransports(false);
    }
  };

  const handleIssuePublicIpCert = async () => {
    if (detectedIps.allPublic.length === 0) return;
    setIssuingIpCert(true);
    setIpCertStatus(null);
    try {
      const overview = await api.issueAcmeCertificate({
        domain: detectedIps.allPublic.join(', '),
        environment: acmeEnvironment,
        challengeType: 'http-01',
        email: acmeEmail.trim() || null,
        autoRenew: true,
        setAsAdmin: true,
      });
      setCertOverview(overview);
      setIpCertStatus({
        ok: true,
        text: `Issued ACME certificate for ${detectedIps.allPublic.join(', ')}.`,
      });
    } catch (err) {
      setIpCertStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'ACME issuance failed. Check port 80 reachability.',
      });
    } finally {
      setIssuingIpCert(false);
    }
  };

  const handleIssueDomainCert = async (challengeOverride?: 'http-01' | 'dns-01') => {
    if (!cleanDomain) {
      setDomainCertStatus({ ok: false, text: 'Enter a domain first.' });
      return;
    }

    const challengeType = challengeOverride ?? (includeWildcard ? 'dns-01' : 'http-01');
    const targetList = includeWildcard ? `${cleanDomain}, *.${cleanDomain}` : cleanDomain;

    setIssuingDomainCert(true);
    setDomainCertStatus(null);
    try {
      const overview = await api.issueAcmeCertificate({
        domain: targetList,
        environment: acmeEnvironment,
        challengeType,
        email: acmeEmail.trim() || null,
        autoRenew: true,
        setAsAdmin: false,
      });
      setCertOverview(overview);
      setDomainCertStatus({
        ok: true,
        text: `Issued ACME certificate (${challengeType}) for ${targetList}.`,
      });
    } catch (err) {
      setDomainCertStatus({
        ok: false,
        text:
          err instanceof Error
            ? err.message
            : 'ACME certificate issuance failed. For DNS-01, delegate the zone in Step 3 first.',
      });
    } finally {
      setIssuingDomainCert(false);
    }
  };

  const handleCreateAuthoritativeZone = async () => {
    if (!cleanDomain) {
      setZoneStatus({ ok: false, text: 'Enter a domain first (in Step 2 or below).' });
      return;
    }

    setCreatingZone(true);
    setZoneStatus(null);
    try {
      const createdZone = await api.createDnsZone({
        name: cleanDomain,
        primaryNs: delegationNsHost,
        adminEmail: `hostmaster.${cleanDomain}`,
        serial: 1,
        refresh: 3600,
        retry: 900,
        expire: 1209600,
        minimumTtl: 60,
        enabled: true,
      });

      await Promise.all(
        zonePreviewRecords.map((rec) =>
          api.addDnsRecord(createdZone.id, {
            name: rec.name,
            type: rec.type,
            value: rec.value,
            ttl: rec.ttl,
            priority: 0,
            weight: 0,
            port: 0,
            enabled: true,
          }),
        ),
      );

      setZoneStatus({
        ok: true,
        text: `Created authoritative zone "${cleanDomain}" with dynamic InterfaceA/InterfaceAAAA (${zoneInterface}) records.`,
      });
    } catch (err) {
      setZoneStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to create authoritative DNS zone.',
      });
    } finally {
      setCreatingZone(false);
    }
  };

  const finishWizard = async (destination: string) => {
    setCompleting(true);
    try {
      await api.setServerSetting('onboarding_completed', 'true');
      await onRefreshAll();
    } catch {
      // Allow leaving wizard even if setting save had a transient issue
    } finally {
      setCompleting(false);
      navigate(destination, { replace: true });
    }
  };

  const registrarZoneSnippet = useMemo(() => {
    const v4 = detectedIps.primaryIpv4 || 'YOUR_PUBLIC_IPV4';
    const v6 = detectedIps.primaryIpv6;
    const targetDomain = cleanDomain || 'dns.example.com';
    const lines = [
      `; Add at parent domain / registrar (DNS-only mode, proxy OFF):`,
      `${delegationNsHost}.   IN  A     ${v4}`,
    ];
    if (v6) {
      lines.push(`${delegationNsHost}.   IN  AAAA  ${v6}`);
    }
    lines.push(`${targetDomain}.       IN  NS    ${delegationNsHost}.`);
    lines.push('');
    lines.push(`; Alternative if you only want DoH on ${targetDomain} without full delegation:`);
    lines.push(`${targetDomain}.       IN  A     ${v4}`);
    if (v6) {
      lines.push(`${targetDomain}.       IN  AAAA  ${v6}`);
    }
    return lines.join('\n');
  }, [detectedIps, cleanDomain, delegationNsHost]);

  const stepItems = [
    { id: 1, num: '01', label: 'Transports' },
    { id: 2, num: '02', label: 'Certificates' },
    { id: 3, num: '03', label: 'Auth Zone' },
    { id: 4, num: '04', label: 'Finish' },
  ];

  const activeStepPercent = step === 0 ? 0 : (step / 4) * 100;

  return (
    <div className="min-h-screen bg-[#141414] px-4 py-8 text-[#d4d4d4]">
      <div className="mx-auto w-full max-w-5xl space-y-5">
        {/* Top brand bar + step progress */}
        <header className="overflow-hidden rounded-lg border border-[#2a2a2a] bg-[#1a1a1a]">
          <div className="flex flex-wrap items-center justify-between gap-4 px-5 py-4">
            <div className="flex items-center gap-3">
              <div className="flex h-9 w-9 items-center justify-center rounded-md bg-[var(--accent)] text-[var(--accent-fg)]">
                <Server className="h-4 w-4" />
              </div>
              <div>
                <div className="text-sm font-semibold tracking-tight text-white">
                  Mendako Initial Setup
                </div>
                <div className="text-[11px] text-zinc-400">
                  DNS transports, public-IP &amp; wildcard ACME, and dynamic authoritative zones
                </div>
              </div>
            </div>

            {step > 0 && (
              <nav className="flex flex-wrap items-center gap-1.5">
                {stepItems.map((s) => {
                  const active = step === s.id;
                  const done = step > s.id;
                  return (
                    <button
                      key={s.id}
                      type="button"
                      onClick={() => setStep(s.id as WizardStep)}
                      className={`inline-flex items-center gap-1.5 rounded-md border px-2.5 py-1.5 text-[11px] transition ${
                        active
                          ? 'border-[var(--accent)] bg-[var(--accent)] font-semibold text-[var(--accent-fg)]'
                          : done
                            ? 'border-emerald-800/60 bg-emerald-950/30 text-emerald-300'
                            : 'border-[#2d2d2d] bg-[#151515] text-zinc-400 hover:border-[#444] hover:text-zinc-200'
                      }`}
                    >
                      <span className="font-mono text-[10px] opacity-80">{s.num}</span>
                      <span>{s.label}</span>
                    </button>
                  );
                })}
              </nav>
            )}
          </div>
          <div className="h-0.5 w-full bg-[#242424]">
            <div
              className="h-full bg-[var(--accent)] transition-all duration-300"
              style={{ width: `${activeStepPercent}%` }}
            />
          </div>
        </header>

        <div className={step > 0 ? 'grid grid-cols-1 gap-5 lg:grid-cols-12' : ''}>
          {/* Main card */}
          <div
            className={`${
              step > 0 ? 'lg:col-span-8' : 'mx-auto max-w-md'
            } rounded-lg border border-[#2a2a2a] bg-[#1a1a1a] p-6`}
          >
            {/* Step 0: Admin password */}
            {step === 0 && (
              <form onSubmit={(e) => void handleAuthSubmit(e)} className="space-y-4">
                <div>
                  <h1 className="text-base font-semibold text-white">
                    {authStatus.configured ? 'Sign in to continue setup' : 'Create Administrator Password'}
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    {authStatus.configured
                      ? 'Authenticate to configure listeners, ACME certificates, and zones.'
                      : 'Protect your Mendako control panel before opening external DNS and ingress ports.'}
                  </p>
                </div>

                <div>
                  <label className="block text-xs font-medium text-zinc-200">
                    {authStatus.configured ? 'Password' : 'New administrator password'}
                  </label>
                  <div className="relative mt-1.5">
                    <Lock className="pointer-events-none absolute left-3 top-2.5 h-3.5 w-3.5 text-zinc-500" />
                    <input
                      type="password"
                      autoFocus
                      value={password}
                      onChange={(e) => setPassword(e.target.value)}
                      placeholder={authStatus.configured ? 'Enter password' : 'At least 6 characters'}
                      className="w-full rounded border border-[#363636] bg-[#141414] py-2 pl-9 pr-3 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                </div>

                {!authStatus.configured && (
                  <div>
                    <label className="block text-xs font-medium text-zinc-200">Confirm password</label>
                    <input
                      type="password"
                      value={confirmPassword}
                      onChange={(e) => setConfirmPassword(e.target.value)}
                      placeholder="Repeat password"
                      className="mt-1.5 w-full rounded border border-[#363636] bg-[#141414] px-3 py-2 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                )}

                {authError && (
                  <div className="rounded border border-red-700/60 bg-red-950/40 px-3 py-2 text-xs text-red-300">
                    {authError}
                  </div>
                )}

                <button
                  type="submit"
                  disabled={authSubmitting}
                  className="inline-flex w-full items-center justify-center gap-2 rounded bg-[var(--accent)] px-4 py-2 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                >
                  {authSubmitting
                    ? 'Please wait...'
                    : authStatus.configured
                      ? 'Sign in and continue'
                      : 'Create password and continue'}
                  <ArrowRight className="h-3.5 w-3.5" />
                </button>
              </form>
            )}

            {/* Step 1: DNS Transports */}
            {step === 1 && (
              <div className="space-y-5">
                <div>
                  <h1 className="text-base font-semibold text-white">
                    Configure DNS Transports
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Choose which DNS listeners to expose. Structured query logging (<code className="text-zinc-200">/querylog</code>) will be enabled while stdout console noise stays off.
                  </p>
                </div>

                <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                  <label
                    className={`flex cursor-pointer items-start justify-between gap-3 rounded-md border p-3.5 transition ${
                      plainEnabled
                        ? 'border-[var(--accent)]/60 bg-[#1e2226]'
                        : 'border-[#2c2c2c] bg-[#151515]'
                    }`}
                  >
                    <div className="flex items-start gap-2.5">
                      <input
                        type="checkbox"
                        checked={plainEnabled}
                        onChange={(e) => setPlainEnabled(e.target.checked)}
                        className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                      />
                      <div>
                        <div className="text-xs font-medium text-white">Plain DNS (UDP &amp; TCP)</div>
                        <div className="mt-0.5 text-[11px] text-zinc-400">
                          Standard LAN DNS &amp; authoritative NS glue.
                        </div>
                      </div>
                    </div>
                    <input
                      type="number"
                      value={plainPort}
                      onChange={(e) => setPlainPort(e.target.value)}
                      className="w-16 rounded border border-[#383838] bg-[#131313] px-2 py-1 text-right font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </label>

                  <label
                    className={`flex cursor-pointer items-start justify-between gap-3 rounded-md border p-3.5 transition ${
                      dotEnabled
                        ? 'border-[var(--accent)]/60 bg-[#1e2226]'
                        : 'border-[#2c2c2c] bg-[#151515]'
                    }`}
                  >
                    <div className="flex items-start gap-2.5">
                      <input
                        type="checkbox"
                        checked={dotEnabled}
                        onChange={(e) => setDotEnabled(e.target.checked)}
                        className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                      />
                      <div>
                        <div className="text-xs font-medium text-white">DNS-over-TLS (DoT)</div>
                        <div className="mt-0.5 text-[11px] text-zinc-400">
                          Android Private DNS, routers &amp; Stubby.
                        </div>
                      </div>
                    </div>
                    <input
                      type="number"
                      value={dotPort}
                      onChange={(e) => setDotPort(e.target.value)}
                      className="w-16 rounded border border-[#383838] bg-[#131313] px-2 py-1 text-right font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </label>

                  <label
                    className={`flex cursor-pointer items-start justify-between gap-3 rounded-md border p-3.5 transition ${
                      doqEnabled
                        ? 'border-[var(--accent)]/60 bg-[#1e2226]'
                        : 'border-[#2c2c2c] bg-[#151515]'
                    }`}
                  >
                    <div className="flex items-start gap-2.5">
                      <input
                        type="checkbox"
                        checked={doqEnabled}
                        onChange={(e) => setDoqEnabled(e.target.checked)}
                        className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                      />
                      <div>
                        <div className="text-xs font-medium text-white">DNS-over-QUIC (DoQ)</div>
                        <div className="mt-0.5 text-[11px] text-zinc-400">
                          Encrypted UDP with 0-RTT connection setup.
                        </div>
                      </div>
                    </div>
                    <input
                      type="number"
                      value={doqPort}
                      onChange={(e) => setDoqPort(e.target.value)}
                      className="w-16 rounded border border-[#383838] bg-[#131313] px-2 py-1 text-right font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </label>

                  <label
                    className={`flex cursor-pointer items-start justify-between gap-3 rounded-md border p-3.5 transition ${
                      dohEnabled
                        ? 'border-[var(--accent)]/60 bg-[#1e2226]'
                        : 'border-[#2c2c2c] bg-[#151515]'
                    }`}
                  >
                    <div className="flex items-start gap-2.5">
                      <input
                        type="checkbox"
                        checked={dohEnabled}
                        onChange={(e) => setDohEnabled(e.target.checked)}
                        className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
                      />
                      <div>
                        <div className="text-xs font-medium text-white">DNS-over-HTTPS (DoH)</div>
                        <div className="mt-0.5 text-[11px] text-zinc-400">
                          RFC 8484 + JSON API (<code className="text-zinc-300">/dns-query</code>).
                        </div>
                      </div>
                    </div>
                    <span className="rounded bg-[#131313] px-2 py-1 font-mono text-[11px] text-zinc-300">
                      :443
                    </span>
                  </label>
                </div>

                <div className="rounded-md border border-[#2a2a2a] bg-[#151515] p-3.5">
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <label className="text-xs font-medium text-zinc-200">Listen IP Binding</label>
                    <span className="text-[11px] text-zinc-400">
                      Recommended: dual-stack <code className="text-zinc-200">::</code>
                    </span>
                  </div>
                  <div className="mt-2 flex flex-wrap items-center gap-2">
                    <input
                      type="text"
                      value={listenAddress}
                      onChange={(e) => setListenAddress(e.target.value)}
                      className="w-48 rounded border border-[#383838] bg-[#121212] px-3 py-1.5 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                    <button
                      type="button"
                      onClick={() => setListenAddress('::')}
                      className={`rounded border px-2.5 py-1.5 font-mono text-[11px] transition ${
                        listenAddress.trim() === '::'
                          ? 'border-[var(--accent)] bg-[var(--accent)]/15 text-white'
                          : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-300 hover:border-[var(--accent)] hover:text-white'
                      }`}
                    >
                      :: (Dual-stack IPv4 + IPv6)
                    </button>
                    <button
                      type="button"
                      onClick={() => setListenAddress('0.0.0.0')}
                      className={`rounded border px-2.5 py-1.5 font-mono text-[11px] transition ${
                        listenAddress.trim() === '0.0.0.0'
                          ? 'border-[var(--accent)] bg-[var(--accent)]/15 text-white'
                          : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-300 hover:border-[var(--accent)] hover:text-white'
                      }`}
                    >
                      0.0.0.0 (IPv4 only)
                    </button>
                  </div>
                </div>

                {transportError && (
                  <div className="rounded border border-red-700/60 bg-red-950/40 px-3 py-2 text-xs text-red-300">
                    {transportError}
                  </div>
                )}

                <div className="flex items-center justify-between border-t border-[#282828] pt-4">
                  <button
                    type="button"
                    onClick={() => setStep(2)}
                    className="text-xs text-zinc-400 hover:text-white"
                  >
                    Skip step
                  </button>
                  <button
                    type="button"
                    onClick={() => void handleSaveTransports()}
                    disabled={savingTransports}
                    className="inline-flex items-center gap-2 rounded bg-[var(--accent)] px-4 py-2 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                  >
                    <Radio className="h-3.5 w-3.5" />
                    {savingTransports ? 'Applying transports...' : 'Save & Continue'}
                  </button>
                </div>
              </div>
            )}

            {/* Step 2: Public IP Certificate & DoH/DoT/DoQ Domain */}
            {step === 2 && (
              <div className="space-y-5">
                <div>
                  <h1 className="text-base font-semibold text-white">
                    TLS Certificates &amp; Encrypted DNS Domain
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Issue a trusted ACME certificate for your public IPv4/IPv6 over HTTP-01 and optionally add a hostname for encrypted DNS.
                  </p>
                </div>

                <div className="space-y-3 rounded-md border border-[#2c2c2c] bg-[#151515] p-4">
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <div>
                      <div className="text-xs font-semibold text-white">
                        1. Public IP Certificate (ACME HTTP-01)
                      </div>
                      <p className="mt-0.5 text-[11px] text-zinc-400">
                        {detectedIps.allPublic.length > 0
                          ? `Detected public IPs: ${detectedIps.allPublic.join(', ')}. Requires external TCP :80 reachable.`
                          : 'No public IP detected on host NICs. You can issue manually later once port 80 is reachable.'}
                      </p>
                    </div>
                    <select
                      value={acmeEnvironment}
                      onChange={(e) => setAcmeEnvironment(e.target.value as 'production' | 'staging')}
                      className="rounded border border-[#383838] bg-[#1b1b1b] px-2.5 py-1 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    >
                      <option value="production">Let&apos;s Encrypt Production</option>
                      <option value="staging">Let&apos;s Encrypt Staging (test)</option>
                    </select>
                  </div>

                  <div className="flex flex-wrap items-end gap-3">
                    <div className="min-w-[220px] flex-1">
                      <label className="block text-[11px] text-zinc-400">
                        Contact email (optional)
                      </label>
                      <input
                        type="email"
                        value={acmeEmail}
                        onChange={(e) => setAcmeEmail(e.target.value)}
                        placeholder="admin@example.com"
                        className="mt-1 w-full rounded border border-[#383838] bg-[#1b1b1b] px-2.5 py-1.5 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                      />
                    </div>
                    <button
                      type="button"
                      disabled={issuingIpCert || detectedIps.allPublic.length === 0}
                      onClick={() => void handleIssuePublicIpCert()}
                      className="inline-flex items-center gap-1.5 rounded bg-[var(--accent)] px-3.5 py-1.5 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                    >
                      <ShieldCheck className="h-3.5 w-3.5" />
                      {issuingIpCert ? 'Issuing IP Certificate...' : 'Issue Public IP ACME Cert'}
                    </button>
                  </div>

                  {ipCertStatus && (
                    <div
                      className={`rounded border px-3 py-2 text-xs ${
                        ipCertStatus.ok
                          ? 'border-emerald-700/60 bg-emerald-950/40 text-emerald-300'
                          : 'border-amber-700/60 bg-amber-950/30 text-amber-300'
                      }`}
                    >
                      {ipCertStatus.text}
                    </div>
                  )}
                </div>

                <div className="space-y-3 rounded-md border border-[#2c2c2c] bg-[#151515] p-4">
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <div>
                      <div className="text-xs font-semibold text-white">
                        2. Hostname for DoH / DoT / DoQ
                      </div>
                      <p className="mt-0.5 text-[11px] text-zinc-400">
                        Android Private DNS, iOS profiles, and browsers expect a domain name.
                      </p>
                    </div>
                    <div className="flex rounded border border-[#333] bg-[#121212] p-0.5 text-[11px]">
                      <button
                        type="button"
                        onClick={() => setWantsDomain(true)}
                        className={`rounded px-2.5 py-1 transition ${
                          wantsDomain
                            ? 'bg-[var(--accent)] font-medium text-[var(--accent-fg)]'
                            : 'text-zinc-400 hover:text-white'
                        }`}
                      >
                        Add domain
                      </button>
                      <button
                        type="button"
                        onClick={() => setWantsDomain(false)}
                        className={`rounded px-2.5 py-1 transition ${
                          !wantsDomain
                            ? 'bg-[#2a2a2a] font-medium text-white'
                            : 'text-zinc-400 hover:text-white'
                        }`}
                      >
                        Skip
                      </button>
                    </div>
                  </div>

                  {wantsDomain && (
                    <div className="space-y-3 pt-1">
                      <div className="flex flex-wrap items-end gap-3">
                        <div className="min-w-[220px] flex-1">
                          <label className="block text-[11px] text-zinc-400">
                            DNS endpoint domain
                          </label>
                          <input
                            type="text"
                            value={dohDomain}
                            onChange={(e) => setDohDomain(e.target.value)}
                            placeholder="dns.example.com"
                            className="mt-1 w-full rounded border border-[#383838] bg-[#1b1b1b] px-3 py-1.5 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                          />
                        </div>

                        <button
                          type="button"
                          disabled={issuingDomainCert || !cleanDomain}
                          onClick={() => void handleIssueDomainCert('http-01')}
                          className="rounded border border-[#3c3c3c] bg-[#1b1b1b] px-3 py-1.5 text-xs font-medium text-white hover:border-[var(--accent)] disabled:opacity-50"
                        >
                          {issuingDomainCert ? 'Issuing...' : 'Issue HTTP-01 Cert'}
                        </button>
                      </div>

                      <label className="flex cursor-pointer items-center gap-2 text-xs text-zinc-300">
                        <input
                          type="checkbox"
                          checked={includeWildcard}
                          onChange={(e) => setIncludeWildcard(e.target.checked)}
                          className="h-3.5 w-3.5 accent-[var(--accent)]"
                        />
                        <span>
                          Also cover wildcard <code className="text-zinc-200">*.{cleanDomain || 'dns.example.com'}</code> (DNS-01 per-client DoT/DoQ aliases)
                        </span>
                      </label>

                      {domainCertStatus && (
                        <div
                          className={`rounded border px-3 py-2 text-xs ${
                            domainCertStatus.ok
                              ? 'border-emerald-700/60 bg-emerald-950/40 text-emerald-300'
                              : 'border-amber-700/60 bg-amber-950/30 text-amber-300'
                          }`}
                        >
                          {domainCertStatus.text}
                        </div>
                      )}
                    </div>
                  )}
                </div>

                <div className="flex items-center justify-between border-t border-[#282828] pt-4">
                  <button
                    type="button"
                    onClick={() => setStep(1)}
                    className="text-xs text-zinc-400 hover:text-white"
                  >
                    Back
                  </button>
                  <button
                    type="button"
                    onClick={() => setStep(wantsDomain ? 3 : 4)}
                    className="inline-flex items-center gap-2 rounded bg-[var(--accent)] px-4 py-2 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)]"
                  >
                    {wantsDomain ? 'Next: Authoritative DNS' : 'Next: Finish'}
                    <ArrowRight className="h-3.5 w-3.5" />
                  </button>
                </div>
              </div>
            )}

            {/* Step 3: Authoritative DNS Zone (InterfaceA / InterfaceAAAA) */}
            {step === 3 && (
              <div className="space-y-5">
                <div>
                  <h1 className="text-base font-semibold text-white">
                    Authoritative DNS Zone &amp; Registrar Glue
                  </h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Mendako binds zone answers dynamically using <code className="text-emerald-300">InterfaceA</code> and <code className="text-emerald-300">InterfaceAAAA</code> records so IPs stay synced with host interfaces.
                  </p>
                </div>

                <div className="grid grid-cols-1 gap-3 rounded-md border border-[#2b2b2b] bg-[#151515] p-3.5 sm:grid-cols-12">
                  <div className="sm:col-span-6">
                    <label className="block text-[11px] text-zinc-400">Domain</label>
                    <input
                      type="text"
                      value={dohDomain}
                      onChange={(e) => setDohDomain(e.target.value)}
                      placeholder="dns.example.com"
                      className="mt-1 w-full rounded border border-[#383838] bg-[#121212] px-3 py-1.5 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                  <div className="sm:col-span-6">
                    <label className="block text-[11px] text-zinc-400">Interface binding (InterfaceA / AAAA)</label>
                    <select
                      value={zoneInterface}
                      onChange={(e) => setZoneInterface(e.target.value)}
                      className="mt-1 w-full rounded border border-[#383838] bg-[#121212] px-2.5 py-1.5 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                    >
                      <option value="auto">auto (Primary public NIC)</option>
                      <option value="public">public (All public NIC IPs)</option>
                      {interfaceOptions.map((nic) => (
                        <option key={nic.name} value={nic.name}>
                          {nic.name} ({nic.ips.slice(0, 2).join(', ') || nic.status})
                        </option>
                      ))}
                    </select>
                  </div>
                </div>

                {/* Live zone records preview */}
                <div className="overflow-hidden rounded-md border border-[#2c2c2c] bg-[#141414]">
                  <div className="flex items-center justify-between border-b border-[#252525] bg-[#181818] px-3.5 py-2 text-xs">
                    <span className="font-medium text-zinc-200">
                      Records to create in Mendako Zone
                    </span>
                    <label className="flex cursor-pointer items-center gap-2 text-[11px] text-zinc-300">
                      <input
                        type="checkbox"
                        checked={hostAuthoritatively}
                        onChange={(e) => setHostAuthoritatively(e.target.checked)}
                        className="h-3.5 w-3.5 accent-[var(--accent)]"
                      />
                      Host in Mendako
                    </label>
                  </div>
                  <table className="w-full text-left font-mono text-[11px]">
                    <thead className="border-b border-[#232323] text-zinc-500">
                      <tr>
                        <th className="px-3 py-1.5">Host</th>
                        <th className="px-3 py-1.5">Type</th>
                        <th className="px-3 py-1.5">Target / Interface</th>
                        <th className="px-3 py-1.5 text-right">TTL</th>
                      </tr>
                    </thead>
                    <tbody className="divide-y divide-[#202020] text-zinc-200">
                      {zonePreviewRecords.map((rec, idx) => (
                        <tr key={`${rec.name}-${rec.type}-${idx}`}>
                          <td className="px-3 py-1.5">{rec.name}</td>
                          <td className="px-3 py-1.5">
                            <span
                              className={
                                rec.type.startsWith('Interface')
                                  ? 'text-emerald-300'
                                  : 'text-zinc-300'
                              }
                            >
                              {rec.type}
                            </span>
                          </td>
                          <td className="px-3 py-1.5 text-zinc-400">{rec.value}</td>
                          <td className="px-3 py-1.5 text-right text-zinc-500">{rec.ttl}s</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>

                {/* Registrar snippet */}
                <div className="overflow-hidden rounded-md border border-[#2c2c2c] bg-[#141414]">
                  <div className="flex items-center justify-between border-b border-[#252525] bg-[#181818] px-3.5 py-2 text-xs">
                    <span className="font-medium text-zinc-200">
                      Parent DNS / Registrar Records
                    </span>
                    <button
                      type="button"
                      onClick={() => void copyText('registrar', registrarZoneSnippet)}
                      className="inline-flex items-center gap-1 rounded border border-[#3a3a3a] bg-[#202020] px-2 py-0.5 text-[11px] text-zinc-300 hover:border-[var(--accent)] hover:text-white"
                    >
                      {copiedKey === 'registrar' ? (
                        <>
                          <Check className="h-3 w-3 text-emerald-400" />
                          Copied
                        </>
                      ) : (
                        <>
                          <Copy className="h-3 w-3" />
                          Copy
                        </>
                      )}
                    </button>
                  </div>
                  <pre className="overflow-x-auto p-3.5 font-mono text-[11px] leading-relaxed text-zinc-200">
                    <code>{registrarZoneSnippet}</code>
                  </pre>
                </div>

                {hostAuthoritatively && (
                  <div className="flex flex-wrap items-center gap-3">
                    <button
                      type="button"
                      disabled={creatingZone || !cleanDomain}
                      onClick={() => void handleCreateAuthoritativeZone()}
                      className="inline-flex items-center gap-1.5 rounded bg-[var(--accent)] px-3.5 py-1.5 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                    >
                      <Globe className="h-3.5 w-3.5" />
                      {creatingZone
                        ? 'Creating Zone...'
                        : `Create Zone "${cleanDomain || 'domain'}"`}
                    </button>

                    {includeWildcard && cleanDomain && (
                      <button
                        type="button"
                        disabled={issuingDomainCert}
                        onClick={() => void handleIssueDomainCert('dns-01')}
                        className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3.5 py-1.5 text-xs font-medium text-white hover:border-[var(--accent)] disabled:opacity-50"
                      >
                        {issuingDomainCert ? 'Issuing Wildcard...' : 'Issue Wildcard Cert (DNS-01)'}
                      </button>
                    )}
                  </div>
                )}

                {zoneStatus && (
                  <div
                    className={`rounded border px-3 py-2 text-xs ${
                      zoneStatus.ok
                        ? 'border-emerald-700/60 bg-emerald-950/40 text-emerald-300'
                        : 'border-amber-700/60 bg-amber-950/30 text-amber-300'
                    }`}
                  >
                    {zoneStatus.text}
                  </div>
                )}

                {domainCertStatus && (
                  <div
                    className={`rounded border px-3 py-2 text-xs ${
                      domainCertStatus.ok
                        ? 'border-emerald-700/60 bg-emerald-950/40 text-emerald-300'
                        : 'border-amber-700/60 bg-amber-950/30 text-amber-300'
                    }`}
                  >
                    {domainCertStatus.text}
                  </div>
                )}

                <div className="flex items-center justify-between border-t border-[#282828] pt-4">
                  <button
                    type="button"
                    onClick={() => setStep(2)}
                    className="text-xs text-zinc-400 hover:text-white"
                  >
                    Back
                  </button>
                  <button
                    type="button"
                    onClick={() => setStep(4)}
                    className="inline-flex items-center gap-2 rounded bg-[var(--accent)] px-4 py-2 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)]"
                  >
                    Continue
                    <ArrowRight className="h-3.5 w-3.5" />
                  </button>
                </div>
              </div>
            )}

            {/* Step 4: Finish */}
            {step === 4 && (
              <div className="space-y-5">
                <div className="flex items-start gap-3">
                  <CheckCircle2 className="mt-0.5 h-5 w-5 shrink-0 text-emerald-400" />
                  <div>
                    <h1 className="text-base font-semibold text-white">Setup Complete</h1>
                    <p className="mt-1 text-xs text-zinc-400">
                      Review your active listeners and jump straight to DNS pipelines, scripts, or SNI proxy rules.
                    </p>
                  </div>
                </div>

                {(transportDone || ipCertStatus?.ok || domainCertStatus?.ok || zoneStatus?.ok) && (
                  <div className="space-y-1 rounded border border-emerald-900/50 bg-emerald-950/20 p-3.5 text-xs text-emerald-200">
                    {transportDone && <div>• DNS transports active ({listenAddress}).</div>}
                    {ipCertStatus?.ok && <div>• {ipCertStatus.text}</div>}
                    {domainCertStatus?.ok && <div>• {domainCertStatus.text}</div>}
                    {zoneStatus?.ok && <div>• {zoneStatus.text}</div>}
                  </div>
                )}

                <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                  <div className="rounded-md border border-[#2b2b2b] bg-[#151515] p-3.5">
                    <div className="flex items-center gap-2 text-xs font-semibold text-white">
                      <Code2 className="h-4 w-4 text-[var(--accent)]" />
                      Custom C# Scripts
                    </div>
                    <p className="mt-1.5 text-[11px] leading-relaxed text-zinc-400">
                      Author Roslyn DNS nodes in <code className="text-zinc-200">/scripts</code> and connect them in <code className="text-zinc-200">/dnspipeline</code>.
                    </p>
                  </div>

                  <div className="rounded-md border border-[#2b2b2b] bg-[#151515] p-3.5">
                    <div className="flex items-center gap-2 text-xs font-semibold text-white">
                      <Shield className="h-4 w-4 text-[var(--accent)]" />
                      SNI Proxy &amp; Tunnels
                    </div>
                    <p className="mt-1.5 text-[11px] leading-relaxed text-zinc-400">
                      Manage TLS/QUIC routes in <code className="text-zinc-200">/sniproxy</code> or TCP/UDP forwarding in <code className="text-zinc-200">/tunnels</code>.
                    </p>
                  </div>

                  <div className="rounded-md border border-[#2b2b2b] bg-[#151515] p-3.5">
                    <div className="flex items-center gap-2 text-xs font-semibold text-white">
                      <Activity className="h-4 w-4 text-[var(--accent)]" />
                      Live DNS Query Log
                    </div>
                    <p className="mt-1.5 text-[11px] leading-relaxed text-zinc-400">
                      Inspect blocked, cached, authoritative, and DoH/DoT/DoQ queries with 1-click <code className="text-zinc-200">Censys</code> &amp; <code className="text-zinc-200">ipapi.is</code> IP lookup in <code className="text-zinc-200">/querylog</code>.
                    </p>
                  </div>

                  <div className="rounded-md border border-[var(--accent)]/40 bg-[#151515] p-3.5">
                    <div className="flex items-center gap-2 text-xs font-semibold text-white">
                      <Settings className="h-4 w-4 text-[var(--accent)]" />
                      Control Panel Settings
                    </div>
                    <p className="mt-1.5 text-[11px] leading-relaxed text-zinc-400">
                      Open <code className="text-zinc-200">/settings</code> anytime for listeners, certificates, theme, and auth, or browse <code className="text-zinc-200">/wiki/1</code>.
                    </p>
                  </div>
                </div>

                <div className="flex flex-wrap items-center justify-between gap-3 border-t border-[#282828] pt-4">
                  <button
                    type="button"
                    onClick={() => setStep(wantsDomain ? 3 : 2)}
                    className="text-xs text-zinc-400 hover:text-white"
                  >
                    Back
                  </button>
                  <div className="flex flex-wrap gap-2">
                    <button
                      type="button"
                      disabled={completing}
                      onClick={() => void finishWizard('/settings')}
                      className="btn-secondary px-3.5 py-2"
                    >
                      <Settings className="h-3.5 w-3.5" aria-hidden="true" />
                      Settings
                    </button>
                    <button
                      type="button"
                      disabled={completing}
                      onClick={() => void finishWizard('/dnspipeline')}
                      className="btn-secondary px-3.5 py-2"
                    >
                      <Sparkles className="h-3.5 w-3.5" aria-hidden="true" />
                      DNS Pipeline
                    </button>
                    <button
                      type="button"
                      disabled={completing}
                      onClick={() => void finishWizard('/main')}
                      className="inline-flex items-center gap-1.5 rounded bg-[var(--accent)] px-4 py-2 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
                    >
                      {completing ? 'Saving...' : 'Go to Dashboard'}
                      <ArrowRight className="h-3.5 w-3.5" />
                    </button>
                  </div>
                </div>
              </div>
            )}
          </div>

          {/* Right rail: Host Snapshot */}
          {step > 0 && (
            <aside className="space-y-4 lg:col-span-4">
              <div className="rounded-lg border border-[#2a2a2a] bg-[#1a1a1a] p-4">
                <div className="flex items-center gap-2 text-xs font-semibold text-white">
                  <Network className="h-3.5 w-3.5 text-[var(--accent)]" />
                  Node Network Snapshot
                </div>
                <div className="mt-3 space-y-2.5 text-xs">
                  <div>
                    <div className="text-[10px] uppercase tracking-wider text-zinc-500">
                      Listen Binding
                    </div>
                    <div className="mt-1 rounded border border-[#272727] bg-[#141414] px-2.5 py-1.5 font-mono text-[11px] text-zinc-200">
                      {listenAddress} · {[
                        plainEnabled ? `${plainPort}/udp+tcp` : null,
                        dotEnabled ? `${dotPort}/dot` : null,
                        doqEnabled ? `${doqPort}/doq` : null,
                        dohEnabled ? '443/doh' : null,
                      ]
                        .filter(Boolean)
                        .join(' · ') || 'none'}
                    </div>
                  </div>

                  <div>
                    <div className="text-[10px] uppercase tracking-wider text-zinc-500">
                      Public IPs
                    </div>
                    {detectedIps.allPublic.length === 0 ? (
                      <div className="mt-1 text-[11px] text-zinc-500">No public IP detected</div>
                    ) : (
                      <div className="mt-1 space-y-1">
                        {detectedIps.allPublic.map((ip) => (
                          <div
                            key={ip}
                            className="flex items-center justify-between gap-2 rounded border border-[#272727] bg-[#141414] px-2.5 py-1 font-mono text-[11px] text-zinc-200"
                          >
                            <span className="truncate">{ip}</span>
                            <div className="flex shrink-0 items-center gap-1.5">
                              <button
                                type="button"
                                onClick={() => void copyText(`ip-${ip}`, ip)}
                                className="text-zinc-500 hover:text-white"
                                title="Copy IP"
                              >
                                {copiedKey === `ip-${ip}` ? (
                                  <Check className="h-3 w-3 text-emerald-400" />
                                ) : (
                                  <Copy className="h-3 w-3" />
                                )}
                              </button>
                              <a
                                href={buildIpLookupUrl(ip)}
                                target="_blank"
                                rel="noopener noreferrer"
                                title={`Inspect ${ip} on Censys`}
                                className="text-zinc-500 hover:text-[var(--accent)]"
                              >
                                <ExternalLink className="h-3 w-3" />
                              </a>
                            </div>
                          </div>
                        ))}
                      </div>
                    )}
                  </div>

                  <div>
                    <div className="text-[10px] uppercase tracking-wider text-zinc-500">
                      Certificates ({certOverview?.certificates.length ?? 0})
                    </div>
                    <div className="mt-1 space-y-1">
                      {(certOverview?.certificates ?? []).slice(0, 3).map((cert) => (
                        <div
                          key={cert.id}
                          className="truncate rounded border border-[#272727] bg-[#141414] px-2.5 py-1 font-mono text-[11px] text-zinc-300"
                          title={cert.domain}
                        >
                          {cert.domain} · {cert.challengeType}
                        </div>
                      ))}
                      {(certOverview?.certificates.length ?? 0) === 0 && (
                        <div className="text-[11px] text-zinc-500">Fallback certificate only</div>
                      )}
                    </div>
                  </div>

                  {cleanDomain && (
                    <div>
                      <div className="text-[10px] uppercase tracking-wider text-zinc-500">
                        Encrypted DNS Endpoint
                      </div>
                      <div className="mt-1 break-all rounded border border-[#272727] bg-[#141414] px-2.5 py-1.5 font-mono text-[11px] text-emerald-300">
                        https://{cleanDomain}/dns-query
                      </div>
                    </div>
                  )}
                </div>
              </div>
            </aside>
          )}
        </div>
      </div>
    </div>
  );
}
