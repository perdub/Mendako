import { useEffect, useMemo, useState, type FormEvent } from 'react';
import { useNavigate } from 'react-router-dom';
import {
  Activity,
  ArrowRight,
  Check,
  CheckCircle2,
  Code2,
  Copy,
  Globe,
  Lock,
  Radio,
  Server,
  Settings,
  Shield,
  ShieldCheck,
  Sparkles,
} from 'lucide-react';
import {
  api,
  type AuthStatus,
  type CertificatesOverview,
  type ServerSetting,
  type ServiceStatus,
} from '../api/client';

interface SingupPageProps {
  authStatus: AuthStatus;
  serviceStatus: ServiceStatus | null;
  serverSettings: ServerSetting[];
  onAuthenticated: (next: AuthStatus) => void;
  onRefreshAll: () => Promise<void>;
}

type WizardStep = 0 | 1 | 2 | 3 | 4;

export function SingupPage({
  authStatus,
  serviceStatus,
  serverSettings,
  onAuthenticated,
  onRefreshAll,
}: SingupPageProps) {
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

  // Step 1: Transports
  const [plainEnabled, setPlainEnabled] = useState(true);
  const [plainPort, setPlainPort] = useState('53');
  const [dotEnabled, setDotEnabled] = useState(true);
  const [dotPort, setDotPort] = useState('853');
  const [doqEnabled, setDoqEnabled] = useState(true);
  const [doqPort, setDoqPort] = useState('853');
  const [dohEnabled, setDohEnabled] = useState(true);
  const [listenAddress, setListenAddress] = useState('0.0.0.0');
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

  // Step 3: Authoritative DNS Zone
  const [hostAuthoritatively, setHostAuthoritatively] = useState(true);
  const [creatingZone, setCreatingZone] = useState(false);
  const [zoneStatus, setZoneStatus] = useState<{ ok: boolean; text: string } | null>(null);
  const [copiedKey, setCopiedKey] = useState<string | null>(null);

  // Step 4: Finish
  const [completing, setCompleting] = useState(false);

  // Load initial settings once authenticated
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
    if (map.has('dns_listen_address')) setListenAddress(map.get('dns_listen_address') || '0.0.0.0');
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

  const detectedIps = useMemo(() => {
    const publicIpv4: string[] = [];
    const publicIpv6: string[] = [];
    const allBindable: string[] = [];

    for (const nic of serviceStatus?.interfaces ?? []) {
      for (const addr of nic.addresses ?? []) {
        if (addr.scope === 'loopback') continue;
        allBindable.push(addr.address);
        if (addr.scope === 'public') {
          if (addr.family === 'IPv4') publicIpv4.push(addr.address);
          if (addr.family === 'IPv6') publicIpv6.push(addr.address);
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
      allBindable,
      primaryIpv4: publicIpv4[0] ?? allBindable.find((x) => !x.includes(':')) ?? '',
      primaryIpv6: publicIpv6[0] ?? allBindable.find((x) => x.includes(':')) ?? '',
    };
  }, [serviceStatus, certOverview]);

  const cleanDomain = useMemo(() => dohDomain.trim().replace(/\.+$/, '').toLowerCase(), [dohDomain]);

  const delegationNsHost = useMemo(() => {
    if (!cleanDomain) return 'ns1.dns-host.example.net';
    const labels = cleanDomain.split('.').filter(Boolean);
    if (labels.length >= 3) {
      return `ns.${labels.slice(1).join('.')}`;
    }
    return `ns1.infra.${cleanDomain.split('.').slice(-2).join('.')}`;
  }, [cleanDomain]);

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
      await Promise.all([
        api.setServerSetting('dns_plain_enabled', String(plainEnabled)),
        api.setServerSetting('dns_listen_address', listenAddress.trim() || '0.0.0.0'),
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
      const records: {
        name: string;
        type: 'A' | 'Aaaa' | 'Txt' | 'Ns';
        value: string;
        ttl: number;
        priority: number;
        weight: number;
        port: number;
        enabled: boolean;
      }[] = [
        {
          name: '@',
          type: 'Txt',
          value: 'mendako authoritative active',
          ttl: 60,
          priority: 0,
          weight: 0,
          port: 0,
          enabled: true,
        },
        {
          name: '@',
          type: 'Ns',
          value: delegationNsHost,
          ttl: 3600,
          priority: 0,
          weight: 0,
          port: 0,
          enabled: true,
        },
      ];

      if (detectedIps.primaryIpv4) {
        records.push({
          name: '@',
          type: 'A',
          value: detectedIps.primaryIpv4,
          ttl: 300,
          priority: 0,
          weight: 0,
          port: 0,
          enabled: true,
        });
      }
      if (detectedIps.primaryIpv6) {
        records.push({
          name: '@',
          type: 'Aaaa',
          value: detectedIps.primaryIpv6,
          ttl: 300,
          priority: 0,
          weight: 0,
          port: 0,
          enabled: true,
        });
      }
      if (includeWildcard && detectedIps.primaryIpv4) {
        records.push({
          name: '*',
          type: 'A',
          value: detectedIps.primaryIpv4,
          ttl: 300,
          priority: 0,
          weight: 0,
          port: 0,
          enabled: true,
        });
      }
      if (includeWildcard && detectedIps.primaryIpv6) {
        records.push({
          name: '*',
          type: 'Aaaa',
          value: detectedIps.primaryIpv6,
          ttl: 300,
          priority: 0,
          weight: 0,
          port: 0,
          enabled: true,
        });
      }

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
        records.map((rec) => api.addDnsRecord(createdZone.id, rec)),
      );

      setZoneStatus({
        ok: true,
        text: `Created authoritative zone "${cleanDomain}" with A/AAAA, NS, and TXT records.`,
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
    { id: 1, label: 'Transports' },
    { id: 2, label: 'Certificates & Domain' },
    { id: 3, label: 'Authoritative DNS' },
    { id: 4, label: 'Finish' },
  ];

  return (
    <div className="flex min-h-screen flex-col items-center justify-center bg-[#181818] px-4 py-8 text-[#cccccc]">
      <div className="w-full max-w-3xl overflow-hidden rounded-lg border border-[#2d2d2d] bg-[#1e1e1e] shadow-2xl">
        {/* Top brand + stepper */}
        <div className="flex flex-wrap items-center justify-between gap-4 border-b border-[#2b2b2b] bg-[#161616] px-6 py-4">
          <div className="flex items-center gap-3">
            <div className="flex h-8 w-8 items-center justify-center rounded bg-[var(--accent)] text-[var(--accent-fg)]">
              <Server className="h-4 w-4" />
            </div>
            <div>
              <div className="text-sm font-semibold text-white">Mendako Setup</div>
              <div className="text-[11px] text-zinc-400">
                Initial configuration for DNS transports, certificates, and zones
              </div>
            </div>
          </div>

          {step > 0 && (
            <div className="flex items-center gap-2 text-[11px]">
              {stepItems.map((s) => {
                const active = step === s.id;
                const done = step > s.id;
                return (
                  <button
                    key={s.id}
                    type="button"
                    onClick={() => setStep(s.id as WizardStep)}
                    className={`flex items-center gap-1.5 rounded px-2.5 py-1 transition ${
                      active
                        ? 'bg-[var(--accent)] font-medium text-[var(--accent-fg)]'
                        : done
                          ? 'bg-[#252a26] text-emerald-300'
                          : 'bg-[#222222] text-zinc-400 hover:text-zinc-200'
                    }`}
                  >
                    <span>{s.id}.</span>
                    <span className="hidden sm:inline">{s.label}</span>
                  </button>
                );
              })}
            </div>
          )}
        </div>

        <div className="p-6">
          {/* Step 0: Admin password setup / login */}
          {step === 0 && (
            <form onSubmit={(e) => void handleAuthSubmit(e)} className="mx-auto max-w-md space-y-4 py-4">
              <div>
                <h1 className="text-base font-semibold text-white">
                  {authStatus.configured ? 'Sign in to continue setup' : 'Create Administrator Password'}
                </h1>
                <p className="mt-1 text-xs text-zinc-400">
                  {authStatus.configured
                    ? 'Authenticate to access the guided Mendako setup wizard.'
                    : 'Set an administrator password to protect the control panel before configuring transports and certificates.'}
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
                    className="w-full rounded border border-[#363636] bg-[#161616] py-2 pl-9 pr-3 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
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
                    className="mt-1.5 w-full rounded border border-[#363636] bg-[#161616] px-3 py-2 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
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

          {/* Step 1: Register DNS transports */}
          {step === 1 && (
            <div className="space-y-5">
              <div>
                <h1 className="text-base font-semibold text-white">
                  Which DNS transports do you want to enable?
                </h1>
                <p className="mt-1 text-xs text-zinc-400">
                  Select listener protocols and ports. Structured query logging (<code className="text-zinc-300">/querylog</code>) will be enabled while noisy console query output stays off.
                </p>
              </div>

              {detectedIps.allBindable.length > 0 && (
                <div className="rounded border border-[#2b2b2b] bg-[#161616] px-3.5 py-2.5 text-xs">
                  <span className="text-zinc-400">Detected host addresses: </span>
                  <span className="font-mono text-zinc-200">
                    {detectedIps.allBindable.slice(0, 6).join(', ')}
                  </span>
                </div>
              )}

              <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                <label className="flex cursor-pointer items-start justify-between gap-3 rounded border border-[#2f2f2f] bg-[#181818] p-3.5 hover:border-[#444]">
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
                        Required for authoritative DNS delegation and standard LAN resolvers.
                      </div>
                    </div>
                  </div>
                  <input
                    type="number"
                    value={plainPort}
                    onChange={(e) => setPlainPort(e.target.value)}
                    className="w-16 rounded border border-[#363636] bg-[#141414] px-2 py-1 text-right font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </label>

                <label className="flex cursor-pointer items-start justify-between gap-3 rounded border border-[#2f2f2f] bg-[#181818] p-3.5 hover:border-[#444]">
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
                        Encrypted DNS over TLS on TCP (Android Private DNS &amp; Stubby).
                      </div>
                    </div>
                  </div>
                  <input
                    type="number"
                    value={dotPort}
                    onChange={(e) => setDotPort(e.target.value)}
                    className="w-16 rounded border border-[#363636] bg-[#141414] px-2 py-1 text-right font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </label>

                <label className="flex cursor-pointer items-start justify-between gap-3 rounded border border-[#2f2f2f] bg-[#181818] p-3.5 hover:border-[#444]">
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
                        Low-latency encrypted DNS over QUIC on UDP.
                      </div>
                    </div>
                  </div>
                  <input
                    type="number"
                    value={doqPort}
                    onChange={(e) => setDoqPort(e.target.value)}
                    className="w-16 rounded border border-[#363636] bg-[#141414] px-2 py-1 text-right font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </label>

                <label className="flex cursor-pointer items-start justify-between gap-3 rounded border border-[#2f2f2f] bg-[#181818] p-3.5 hover:border-[#444]">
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
                        Browsers, iOS, and per-client tokenized URLs on port 443.
                      </div>
                    </div>
                  </div>
                  <span className="rounded bg-[#222] px-2 py-1 font-mono text-[11px] text-zinc-400">
                    :443
                  </span>
                </label>
              </div>

              <div>
                <label className="block text-xs font-medium text-zinc-200">Listen IP address</label>
                <div className="mt-1.5 flex flex-wrap items-center gap-2">
                  <input
                    type="text"
                    value={listenAddress}
                    onChange={(e) => setListenAddress(e.target.value)}
                    className="w-56 rounded border border-[#363636] bg-[#161616] px-3 py-1.5 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                  <button
                    type="button"
                    onClick={() => setListenAddress('0.0.0.0')}
                    className="rounded border border-[#333] bg-[#181818] px-2.5 py-1 font-mono text-[11px] text-zinc-300 hover:border-[var(--accent)]"
                  >
                    0.0.0.0 (All IPv4)
                  </button>
                  <button
                    type="button"
                    onClick={() => setListenAddress('::')}
                    className="rounded border border-[#333] bg-[#181818] px-2.5 py-1 font-mono text-[11px] text-zinc-300 hover:border-[var(--accent)]"
                  >
                    :: (Dual-stack)
                  </button>
                </div>
              </div>

              {transportError && (
                <div className="rounded border border-red-700/60 bg-red-950/40 px-3 py-2 text-xs text-red-300">
                  {transportError}
                </div>
              )}

              <div className="flex items-center justify-between border-t border-[#2b2b2b] pt-4">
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

          {/* Step 2: Public IP ACME Certificate + Optional Domain for DoH/DoT/DoQ */}
          {step === 2 && (
            <div className="space-y-5">
              <div>
                <h1 className="text-base font-semibold text-white">
                  TLS Certificates &amp; Encrypted DNS Domain
                </h1>
                <p className="mt-1 text-xs text-zinc-400">
                  Issue trusted Let&apos;s Encrypt certificates for your public IP address and optionally add a domain for DoH / DoT / DoQ.
                </p>
              </div>

              {/* Public IP ACME Certificate box */}
              <div className="space-y-3 rounded border border-[#2f2f2f] bg-[#161616] p-4">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div>
                    <div className="text-xs font-semibold text-white">
                      1. Public IP Certificate (ACME, not self-signed)
                    </div>
                    <p className="mt-0.5 text-[11px] text-zinc-400">
                      {detectedIps.allPublic.length > 0
                        ? `Public IPs detected (${detectedIps.allPublic.join(', ')}). Let's Encrypt can issue a real short-lived IP certificate over HTTP-01 (port 80).`
                        : 'No public IP was detected on host NICs; ACME IP issuance is available once a public IP is bound and port 80 is reachable.'}
                    </p>
                  </div>
                  <select
                    value={acmeEnvironment}
                    onChange={(e) => setAcmeEnvironment(e.target.value as 'production' | 'staging')}
                    className="rounded border border-[#363636] bg-[#1e1e1e] px-2.5 py-1 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  >
                    <option value="production">Let&apos;s Encrypt Production</option>
                    <option value="staging">Let&apos;s Encrypt Staging (test)</option>
                  </select>
                </div>

                <div className="flex flex-wrap items-end gap-3">
                  <div className="min-w-[220px] flex-1">
                    <label className="block text-[11px] text-zinc-400">
                      Contact email (optional, for renewal alerts)
                    </label>
                    <input
                      type="email"
                      value={acmeEmail}
                      onChange={(e) => setAcmeEmail(e.target.value)}
                      placeholder="admin@example.com"
                      className="mt-1 w-full rounded border border-[#363636] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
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

              {/* Domain for DoH / DoT / DoQ */}
              <div className="space-y-3 rounded border border-[#2f2f2f] bg-[#161616] p-4">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div>
                    <div className="text-xs font-semibold text-white">
                      2. Add a domain for DoH / DoT / DoQ?
                    </div>
                    <p className="mt-0.5 text-[11px] text-zinc-400">
                      Clients like Android Private DNS, iOS, and browsers need a hostname rather than a raw IP.
                    </p>
                  </div>
                  <div className="flex gap-1.5 text-xs">
                    <button
                      type="button"
                      onClick={() => setWantsDomain(true)}
                      className={`rounded border px-2.5 py-1 ${
                        wantsDomain
                          ? 'border-[var(--accent)] bg-[var(--accent)] font-medium text-[var(--accent-fg)]'
                          : 'border-[#333] bg-[#1e1e1e] text-zinc-300'
                      }`}
                    >
                      Yes, add domain
                    </button>
                    <button
                      type="button"
                      onClick={() => setWantsDomain(false)}
                      className={`rounded border px-2.5 py-1 ${
                        !wantsDomain
                          ? 'border-[var(--accent)] bg-[var(--accent)] font-medium text-[var(--accent-fg)]'
                          : 'border-[#333] bg-[#1e1e1e] text-zinc-300'
                      }`}
                    >
                      No, skip domain
                    </button>
                  </div>
                </div>

                {wantsDomain && (
                  <div className="space-y-3 pt-1">
                    <div className="flex flex-wrap items-end gap-3">
                      <div className="min-w-[240px] flex-1">
                        <label className="block text-[11px] text-zinc-400">
                          Domain name for DNS endpoints
                        </label>
                        <input
                          type="text"
                          value={dohDomain}
                          onChange={(e) => setDohDomain(e.target.value)}
                          placeholder="dns.example.com"
                          className="mt-1 w-full rounded border border-[#363636] bg-[#1e1e1e] px-3 py-1.5 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                        />
                      </div>

                      <button
                        type="button"
                        disabled={issuingDomainCert || !cleanDomain}
                        onClick={() => void handleIssueDomainCert('http-01')}
                        className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-1.5 text-xs font-medium text-white hover:border-[var(--accent)] disabled:opacity-50"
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
                        Also need wildcard <code className="text-zinc-200">*.{cleanDomain || 'dns.example.com'}</code> (for per-client DoT/DoQ subdomain aliases via DNS-01)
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

              <div className="flex items-center justify-between border-t border-[#2b2b2b] pt-4">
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
                  {wantsDomain ? 'Next: Authoritative DNS Setup' : 'Next: Finish'}
                  <ArrowRight className="h-3.5 w-3.5" />
                </button>
              </div>
            </div>
          )}

          {/* Step 3: Authoritative DNS Zone & Registrar Records */}
          {step === 3 && (
            <div className="space-y-5">
              <div>
                <h1 className="text-base font-semibold text-white">
                  Authoritative DNS Setup &amp; Required Registrar Records
                </h1>
                <p className="mt-1 text-xs text-zinc-400">
                  To serve <code className="text-zinc-200">{cleanDomain || 'your domain'}</code>, per-client aliases, or wildcard DNS-01 certificates, create the records below at your registrar or Cloudflare (proxy disabled).
                </p>
              </div>

              <div className="flex flex-wrap items-center gap-3 rounded border border-[#2b2b2b] bg-[#161616] p-3.5">
                <Globe className="h-4 w-4 text-[var(--accent)]" />
                <input
                  type="text"
                  value={dohDomain}
                  onChange={(e) => setDohDomain(e.target.value)}
                  placeholder="dns.example.com"
                  className="min-w-[200px] flex-1 rounded border border-[#363636] bg-[#1e1e1e] px-3 py-1.5 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                />
                <label className="flex cursor-pointer items-center gap-2 text-xs text-zinc-200">
                  <input
                    type="checkbox"
                    checked={hostAuthoritatively}
                    onChange={(e) => setHostAuthoritatively(e.target.checked)}
                    className="h-3.5 w-3.5 accent-[var(--accent)]"
                  />
                  Host zone in Mendako
                </label>
              </div>

              <div className="overflow-hidden rounded border border-[#2f2f2f] bg-[#141414]">
                <div className="flex items-center justify-between border-b border-[#262626] bg-[#1b1b1b] px-3.5 py-2 text-xs">
                  <span className="font-medium text-zinc-200">
                    Records to add at your domain registrar / parent DNS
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
                <pre className="overflow-x-auto p-3.5 font-mono text-xs leading-relaxed text-zinc-200">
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
                      : `Create Zone "${cleanDomain || 'domain'}" in Mendako`}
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

              <div className="flex items-center justify-between border-t border-[#2b2b2b] pt-4">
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

          {/* Step 4: Summary, Scripting/Proxy capabilities & Where to open Settings */}
          {step === 4 && (
            <div className="space-y-5">
              <div className="flex items-start gap-3">
                <CheckCircle2 className="mt-0.5 h-5 w-5 shrink-0 text-emerald-400" />
                <div>
                  <h1 className="text-base font-semibold text-white">Mendako is Ready</h1>
                  <p className="mt-1 text-xs text-zinc-400">
                    Your base DNS configuration is complete. Here is what you set up and what you can configure next.
                  </p>
                </div>
              </div>

              {(transportDone || ipCertStatus?.ok || domainCertStatus?.ok || zoneStatus?.ok) && (
                <div className="rounded border border-emerald-900/50 bg-emerald-950/20 p-3.5 text-xs text-emerald-200 space-y-1">
                  {transportDone && <div>• DNS transports saved and active ({listenAddress}).</div>}
                  {ipCertStatus?.ok && <div>• {ipCertStatus.text}</div>}
                  {domainCertStatus?.ok && <div>• {domainCertStatus.text}</div>}
                  {zoneStatus?.ok && <div>• {zoneStatus.text}</div>}
                </div>
              )}

              <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                <div className="rounded border border-[#2b2b2b] bg-[#161616] p-3.5">
                  <div className="flex items-center gap-2 text-xs font-semibold text-white">
                    <Code2 className="h-4 w-4 text-[var(--accent)]" />
                    Write Custom C# Scripts
                  </div>
                  <p className="mt-1.5 text-[11px] leading-relaxed text-zinc-400">
                    Open <span className="text-zinc-200">Scripts</span> (<code className="text-zinc-300">/scripts</code>) to build custom Roslyn DNS nodes and wire them in <span className="text-zinc-200">DNS Pipeline</span> (<code className="text-zinc-300">/dnspipeline</code>).
                  </p>
                </div>

                <div className="rounded border border-[#2b2b2b] bg-[#161616] p-3.5">
                  <div className="flex items-center gap-2 text-xs font-semibold text-white">
                    <Shield className="h-4 w-4 text-[var(--accent)]" />
                    Configure SNI Proxy &amp; Tunnels
                  </div>
                  <p className="mt-1.5 text-[11px] leading-relaxed text-zinc-400">
                    Route TLS/QUIC domains through <span className="text-zinc-200">SNI Proxy</span> (<code className="text-zinc-300">/sniproxy</code>) or forward TCP/UDP ports in <span className="text-zinc-200">Tunnels</span> (<code className="text-zinc-300">/tunnels</code>).
                  </p>
                </div>

                <div className="rounded border border-[#2b2b2b] bg-[#161616] p-3.5">
                  <div className="flex items-center gap-2 text-xs font-semibold text-white">
                    <Activity className="h-4 w-4 text-[var(--accent)]" />
                    Inspect Live DNS Query Log
                  </div>
                  <p className="mt-1.5 text-[11px] leading-relaxed text-zinc-400">
                    Monitor blocked, cached, authoritative, and upstream queries in <span className="text-zinc-200">Query Log</span> (<code className="text-zinc-300">/querylog</code>) without flooding console logs.
                  </p>
                </div>

                <div className="rounded border border-[var(--accent)]/40 bg-[#161616] p-3.5">
                  <div className="flex items-center gap-2 text-xs font-semibold text-white">
                    <Settings className="h-4 w-4 text-[var(--accent)]" />
                    How to Open Settings Anytime
                  </div>
                  <p className="mt-1.5 text-[11px] leading-relaxed text-zinc-400">
                    Click <span className="text-white">Settings</span> at the bottom of the left sidebar (or visit <code className="text-zinc-200">/settings</code>) to change transports, ports, query/console logging, theme, or passwords. Full guides live in <code className="text-zinc-200">/wiki/1</code>.
                  </p>
                </div>
              </div>

              <div className="flex flex-wrap items-center justify-between gap-3 border-t border-[#2b2b2b] pt-4">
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
                    className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#181818] px-3.5 py-2 text-xs font-medium text-zinc-200 hover:border-white disabled:opacity-50"
                  >
                    <Settings className="h-3.5 w-3.5" />
                    Open Settings
                  </button>
                  <button
                    type="button"
                    disabled={completing}
                    onClick={() => void finishWizard('/dnspipeline')}
                    className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#181818] px-3.5 py-2 text-xs font-medium text-zinc-200 hover:border-white disabled:opacity-50"
                  >
                    <Sparkles className="h-3.5 w-3.5" />
                    Open DNS Pipeline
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
      </div>
    </div>
  );
}
