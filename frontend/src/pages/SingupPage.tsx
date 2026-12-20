import { useEffect, useMemo, useState, type FormEvent } from 'react';
import { useNavigate } from 'react-router-dom';
import { Check, ChevronLeft, Eye, EyeOff, Lock, RefreshCw } from 'lucide-react';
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

type SetupStep = 1 | 2 | 3 | 4 | 5 | 6;
const TOTAL_STEPS = 6;

function generateStrongPassword(length = 20): string {
  const chars = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*';
  const buf = new Uint32Array(length);
  crypto.getRandomValues(buf);
  let out = '';
  for (let i = 0; i < length; i += 1) {
    out += chars[buf[i] % chars.length];
  }
  return out;
}

function StepDots({ step }: { step: SetupStep }) {
  return (
    <div className="flex items-center gap-1.5" aria-label={`Step ${step} of ${TOTAL_STEPS}`}>
      {([1, 2, 3, 4, 5, 6, 7] as SetupStep[]).map((n) => (
        <span
          key={n}
          className={
            n === step
              ? 'h-1.5 w-5 rounded-full bg-[var(--accent)] transition-all'
              : n < step
                ? 'h-1.5 w-1.5 rounded-full bg-[var(--accent)] opacity-40'
                : 'h-1.5 w-1.5 rounded-full bg-[#333333]'
          }
        />
      ))}
    </div>
  );
}

export function SingupPage({
  authStatus,
  serviceStatus,
  serverSettings,
  onAuthenticated,
  onRefreshAll,
}: SingupPageProps) {
  const navigate = useNavigate();

  const initialStep: SetupStep =
    !authStatus.configured || !authStatus.authenticated ? 1 : 2;

  const [step, setStep] = useState<SetupStep>(initialStep);

  useEffect(() => {
    if (!authStatus.configured || !authStatus.authenticated) {
      setStep(1);
    } else if (step === 1) {
      setStep(2);
    }
  }, [authStatus.configured, authStatus.authenticated, step]);

  // Step 1: Admin Password
  const [password, setPassword] = useState('');
  const [confirmPassword, setConfirmPassword] = useState('');
  const [showPassword, setShowPassword] = useState(false);
  const [authSubmitting, setAuthSubmitting] = useState(false);
  const [authError, setAuthError] = useState<string | null>(null);
  const [authNotice, setAuthNotice] = useState<string | null>(null);

  // Step 2: Listen IP
  const [listenAddress, setListenAddress] = useState('::');

  // Step 3: Plain DNS
  const [plainEnabled, setPlainEnabled] = useState(true);
  const [plainPort, setPlainPort] = useState('53');

  // Step 4: Encrypted DNS
  const [encryptedEnabled, setEncryptedEnabled] = useState(true);
  const [dotEnabled, setDotEnabled] = useState(true);
  const [dotPort, setDotPort] = useState('853');
  const [doqEnabled, setDoqEnabled] = useState(true);
  const [doqPort, setDoqPort] = useState('853');
  const [dohEnabled, setDohEnabled] = useState(true);
  const [savingTransports, setSavingTransports] = useState(false);
  const [transportError, setTransportError] = useState<string | null>(null);

  // Step 5: Certificates
  const [certOverview, setCertOverview] = useState<CertificatesOverview | null>(null);
  const [dohDomain, setDohDomain] = useState('');
  const [includeWildcard, setIncludeWildcard] = useState(true);
  const [acmeEmail, setAcmeEmail] = useState('');
  const [acmeEnvironment, setAcmeEnvironment] = useState<'production' | 'staging'>('production');
  const [issuingCerts, setIssuingCerts] = useState(false);
  const [certStatus, setCertStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // Step 5: Domain, Authoritative Zone & TLS Certificates
  const [zoneInterface, setZoneInterface] = useState('auto');
  const [zoneCreated, setZoneCreated] = useState(false);
  const [copiedGlue, setCopiedGlue] = useState(false);

  // Step 6: Finish
  const [completing, setCompleting] = useState(false);

  useEffect(() => {
    if (!authStatus.configured || !authStatus.authenticated) return;
    const map = new Map(serverSettings.map((s) => [s.key, s.value ?? '']));
    if (map.has('dns_listen_address')) setListenAddress(map.get('dns_listen_address') || '::');
    if (map.has('dns_plain_enabled')) setPlainEnabled(map.get('dns_plain_enabled') !== 'false');
    if (map.has('dns_port')) setPlainPort(map.get('dns_port') || '53');
    const dot = map.has('dns_dot_enabled') ? map.get('dns_dot_enabled') !== 'false' : true;
    const doq = map.has('dns_doq_enabled') ? map.get('dns_doq_enabled') !== 'false' : true;
    const doh = map.has('doh_enabled') ? map.get('doh_enabled') !== 'false' : true;
    setDotEnabled(dot);
    setDoqEnabled(doq);
    setDohEnabled(doh);
    setEncryptedEnabled(dot || doq || doh);
    if (map.has('dns_dot_port')) setDotPort(map.get('dns_dot_port') || '853');
    if (map.has('dns_doq_port')) setDoqPort(map.get('dns_doq_port') || '853');
  }, [authStatus.configured, authStatus.authenticated, serverSettings]);

  useEffect(() => {
    if (!authStatus.configured || !authStatus.authenticated) return;
    void (async () => {
      try {
        const overview = await api.getCertificates();
        setCertOverview(overview);
        if (overview.acme?.email) setAcmeEmail(overview.acme.email);
      } catch {
        // Ignore until certificates endpoint is ready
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
        return { name: nic.name, ips, hasV4, hasV6 };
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

    for (const ip of certOverview?.detectedPublicIps ?? []) {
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
      primaryIpv4: publicIpv4[0] ?? allBindable.find((x) => !x.includes(':')) ?? '',
      primaryIpv6: publicIpv6[0] ?? allBindable.find((x) => x.includes(':')) ?? '',
    };
  }, [serviceStatus, certOverview]);

  const cleanDomain = useMemo(() => dohDomain.trim().replace(/\.+$/, '').toLowerCase(), [dohDomain]);

  const delegationNsHost = useMemo(() => {
    if (!cleanDomain) return 'ns.example.com';
    const labels = cleanDomain.split('.');
    if (labels.length >= 3) {
      return `ns.${labels.slice(1).join('.')}`;
    }
    return `ns.${cleanDomain}`;
  }, [cleanDomain]);

  const selectedNicCaps = useMemo(() => {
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

  const zonePreviewRecords = useMemo(() => {
    const recs: { name: string; type: 'Ns' | 'InterfaceA' | 'InterfaceAAAA'; value: string; ttl: number }[] = [
      { name: '@', type: 'Ns', value: delegationNsHost, ttl: 3600 },
    ];
    if (selectedNicCaps.hasV4) {
      recs.push({ name: '@', type: 'InterfaceA', value: zoneInterface, ttl: 300 });
      recs.push({ name: '*', type: 'InterfaceA', value: zoneInterface, ttl: 300 });
    }
    if (selectedNicCaps.hasV6) {
      recs.push({ name: '@', type: 'InterfaceAAAA', value: zoneInterface, ttl: 300 });
      recs.push({ name: '*', type: 'InterfaceAAAA', value: zoneInterface, ttl: 300 });
    }
    return recs;
  }, [delegationNsHost, selectedNicCaps.hasV4, selectedNicCaps.hasV6, zoneInterface]);

  const registrarGlueSnippet = useMemo(() => {
    const v4 = detectedIps.primaryIpv4 || 'YOUR_PUBLIC_IPV4';
    const v6 = detectedIps.primaryIpv6;
    const targetDomain = cleanDomain || 'dns.example.com';
    const lines = [`${delegationNsHost}.   IN  A     ${v4}`];
    if (v6) {
      lines.push(`${delegationNsHost}.   IN  AAAA  ${v6}`);
    }
    lines.push(`${targetDomain}.  IN  NS    ${delegationNsHost}.`);
    return lines.join('\n');
  }, [detectedIps.primaryIpv4, detectedIps.primaryIpv6, cleanDomain, delegationNsHost]);

  const handleGeneratePassword = () => {
    const generated = generateStrongPassword(20);
    setPassword(generated);
    setConfirmPassword(generated);
    setShowPassword(true);
    setAuthError(null);
    if (navigator.clipboard) {
      navigator.clipboard.writeText(generated).catch(() => {});
    }
    setAuthNotice('Generated strong 20-character password and copied to clipboard.');
  };

  const handleAuthSubmit = async (e: FormEvent) => {
    e.preventDefault();
    setAuthError(null);
    setAuthNotice(null);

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
      setAuthError('Enter the administrator password.');
      return;
    }

    setAuthSubmitting(true);
    try {
      const next = authStatus.configured
        ? await api.login(password)
        : await api.setupPassword(password);
      onAuthenticated(next);
      await onRefreshAll();
      setStep(2);
    } catch (err) {
      setAuthError(err instanceof Error ? err.message : 'Authentication failed.');
    } finally {
      setAuthSubmitting(false);
    }
  };

  const handleSaveTransportsAndContinue = async () => {
    setSavingTransports(true);
    setTransportError(null);
    const useDot = encryptedEnabled && dotEnabled;
    const useDoq = encryptedEnabled && doqEnabled;
    const useDoh = encryptedEnabled && dohEnabled;
    try {
      await Promise.all([
        api.setServerSetting('dns_listen_address', listenAddress.trim() || '::'),
        api.setServerSetting('dns_plain_enabled', String(plainEnabled)),
        api.setServerSetting('dns_port', plainPort.trim() || '53'),
        api.setServerSetting('dns_dot_enabled', String(useDot)),
        api.setServerSetting('dns_dot_port', dotPort.trim() || '853'),
        api.setServerSetting('dns_doq_enabled', String(useDoq)),
        api.setServerSetting('dns_doq_port', doqPort.trim() || '853'),
        api.setServerSetting('doh_enabled', String(useDoh)),
        api.setServerSetting('dns_query_logging', 'true'),
        api.setServerSetting('dns_console_query_logging', 'false'),
      ]);
      await api.reloadDns();
      await onRefreshAll();
      setStep(encryptedEnabled ? 5 : 6);
    } catch (err) {
      setTransportError(err instanceof Error ? err.message : 'Failed to save transport configuration.');
    } finally {
      setSavingTransports(false);
    }
  };

  const ensureAuthoritativeZoneExists = async (): Promise<boolean> => {
    if (!cleanDomain) return false;
    try {
      const existing = await api.getDnsZones();
      if (existing.some((z) => z.name.toLowerCase().replace(/\.$/, '') === cleanDomain.toLowerCase())) {
        setZoneCreated(true);
        return true;
      }

      const created = await api.createDnsZone({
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
          api.addDnsRecord(created.id, {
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

      setZoneCreated(true);
      await onRefreshAll();
      return true;
    } catch {
      return false;
    }
  };

  const handleIssueCertificates = async () => {
    setIssuingCerts(true);
    setCertStatus(null);
    const messages: string[] = [];
    const errors: string[] = [];
    let zoneAutoCreated = false;
    let ipCertIssued = false;
    let domainCertIssued = false;

    const tryIssue = async (
      domain: string,
      challengeType: 'http-01' | 'dns-01',
      setAsAdmin: boolean,
    ): Promise<{ ok: true } | { ok: false; error: string }> => {
      try {
        const overview = await api.issueAcmeCertificate({
          domain,
          environment: acmeEnvironment,
          challengeType,
          email: acmeEmail.trim() || null,
          autoRenew: true,
          setAsAdmin,
        });
        setCertOverview(overview);
        return { ok: true };
      } catch (err) {
        return { ok: false, error: err instanceof Error ? err.message : 'Unknown error' };
      }
    };

    try {
      if (acmeEmail.trim() && certOverview?.acme && acmeEmail.trim() !== (certOverview.acme.email ?? '')) {
        try {
          await api.saveAcmeConfig({
            enabled: certOverview.acme.enabled,
            environment: acmeEnvironment,
            challengeType: includeWildcard ? 'dns-01' : certOverview.acme.challengeType,
            email: acmeEmail.trim(),
            targetMode: certOverview.acme.targetMode,
            manualIdentifiers: certOverview.acme.manualIdentifiers,
          });
        } catch {
          // non-fatal
        }
      }

      if (cleanDomain && includeWildcard) {
        zoneAutoCreated = await ensureAuthoritativeZoneExists();
      }

      // 1. Public IP certificate: try combined IPv4+IPv6 SAN first, then fallback to each IP individually.
      if (detectedIps.allPublic.length > 0) {
        const combinedIpResult = await tryIssue(detectedIps.allPublic.join(', '), 'http-01', true);
        if (combinedIpResult.ok) {
          ipCertIssued = true;
          messages.push(`IP cert (${detectedIps.allPublic.join(', ')})`);
        } else if (detectedIps.allPublic.length > 1) {
          const orderedIps = [...detectedIps.publicIpv4, ...detectedIps.publicIpv6];
          const singleIssued: string[] = [];
          const singleErrors: string[] = [];

          for (const ip of orderedIps) {
            const res = await tryIssue(ip, 'http-01', !ipCertIssued);
            if (res.ok) {
              ipCertIssued = true;
              singleIssued.push(ip);
            } else {
              singleErrors.push(`${ip}: ${res.error}`);
            }
          }

          if (singleIssued.length > 0) {
            messages.push(`IP cert fallback (${singleIssued.join(', ')})`);
          }
          if (singleErrors.length > 0) {
            console.warn('[Mendako Setup] IP certificate issuance partial/failed:', singleErrors.join('; '));
            if (!cleanDomain) {
              errors.push(`IP cert partial/failed: ${singleErrors.join('; ')}`);
            }
          }
        } else {
          console.warn('[Mendako Setup] IP certificate issuance failed:', combinedIpResult.error);
          if (!cleanDomain) {
            errors.push(`IP cert failed: ${combinedIpResult.error}`);
          }
        }
      }

      // 2. Domain certificate: try combined domain + *.domain (DNS-01) first,
      // then fallback to bare domain (DNS-01) and *.domain (DNS-01) separately.
      if (cleanDomain) {
        if (includeWildcard) {
          const combinedDom = `${cleanDomain}, *.${cleanDomain}`;
          const combinedDomResult = await tryIssue(combinedDom, 'dns-01', !ipCertIssued);
          if (combinedDomResult.ok) {
            domainCertIssued = true;
            messages.push(`Domain cert (${combinedDom})`);
          } else {
            const fallbackIssued: string[] = [];
            const fallbackErrors: string[] = [];

            const bareRes = await tryIssue(cleanDomain, 'dns-01', !ipCertIssued && !domainCertIssued);
            if (bareRes.ok) {
              domainCertIssued = true;
              fallbackIssued.push(`${cleanDomain} [dns-01]`);
            } else {
              fallbackErrors.push(`${cleanDomain}: ${bareRes.error}`);
            }

            const wildcardRes = await tryIssue(`*.${cleanDomain}`, 'dns-01', !ipCertIssued && !domainCertIssued);
            if (wildcardRes.ok) {
              domainCertIssued = true;
              fallbackIssued.push(`*.${cleanDomain} [dns-01]`);
            } else {
              fallbackErrors.push(`*.${cleanDomain}: ${wildcardRes.error}`);
            }

            if (fallbackIssued.length > 0) {
              messages.push(`Domain cert fallback (${fallbackIssued.join(', ')})`);
            }
            if (fallbackErrors.length > 0) {
              errors.push(
                `Domain cert partial/failed: ${fallbackErrors.join('; ')}${
                  zoneAutoCreated
                    ? ` Authoritative zone "${cleanDomain}" was created — make sure the NS/A records above are added at your registrar before retrying.`
                    : ''
                }`,
              );
            }
          }
        } else {
          const bareRes = await tryIssue(cleanDomain, 'http-01', !ipCertIssued);
          if (bareRes.ok) {
            domainCertIssued = true;
            messages.push(`Domain cert (${cleanDomain})`);
          } else {
            errors.push(`Domain cert failed: ${bareRes.error}`);
          }
        }
      }

      if (messages.length === 0 && errors.length === 0) {
        setCertStatus({ ok: false, text: 'Enter a domain name (or ensure a public IP is detected).' });
        return;
      }

      if (errors.length > 0 && messages.length === 0) {
        setCertStatus({ ok: false, text: errors.join(' | ') });
        return;
      }

      if (errors.length > 0) {
        setCertStatus({
          ok: true,
          text: `Issued: ${messages.join(' + ')}. Warning: ${errors.join(' | ')}`,
        });
        if (!cleanDomain || domainCertIssued) {
          setStep(6);
        }
        return;
      }

      setCertStatus({ ok: true, text: `Issued ACME certificates: ${messages.join(' + ')}.` });
      setStep(6);
    } finally {
      setIssuingCerts(false);
    }
  };

  const handleCreateZoneOnly = async () => {
    if (!cleanDomain) {
      setCertStatus({ ok: false, text: 'Enter a domain name first.' });
      return;
    }

    setIssuingCerts(true);
    setCertStatus(null);
    try {
      const ok = await ensureAuthoritativeZoneExists();
      if (!ok) {
        setCertStatus({ ok: false, text: 'Failed to create authoritative DNS zone.' });
        return;
      }

      setStep(6);
    } finally {
      setIssuingCerts(false);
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

  const handleBack = () => {
    if (step <= 2) {
      if (!authStatus.configured || !authStatus.authenticated) setStep(1);
      return;
    }
    if (step === 6 && !encryptedEnabled) {
      setStep(4);
      return;
    }
    setStep((prev) => (prev - 1) as SetupStep);
  };

  const containerWidth = step === 6 ? 'max-w-lg' : 'max-w-md';

  const activeEncryptedSummary = [
    dotEnabled ? 'DoT' : null,
    doqEnabled ? 'DoQ' : null,
    dohEnabled ? 'DoH' : null,
  ]
    .filter(Boolean)
    .join(' · ');

  return (
    <div className="flex min-h-screen flex-col bg-[#181818] text-[#d4d4d4] antialiased">
      {/* Minimal Top Bar */}
      <header className={`mx-auto flex w-full ${containerWidth} items-center justify-between px-6 pt-10`}>
        {step === 1 || (step === 2 && authStatus.configured && authStatus.authenticated) ? (
          <div className="flex items-center gap-2">
            <div className="flex h-6 w-6 items-center justify-center overflow-hidden rounded bg-[var(--accent)]/15 ring-1 ring-[var(--accent)]/30">
              <img src="/icon.png" alt="Mendako" className="h-4 w-4 object-contain" />
            </div>
            <span className="text-xs font-semibold text-white">Mendako</span>
          </div>
        ) : (
          <button
            type="button"
            onClick={handleBack}
            className="inline-flex items-center gap-1.5 text-xs font-medium text-zinc-400 hover:text-white"
          >
            <ChevronLeft className="h-3.5 w-3.5" aria-hidden="true" />
            Back
          </button>
        )}
        <StepDots step={step} />
      </header>

      {/* Centered Question */}
      <main className={`mx-auto flex w-full ${containerWidth} flex-1 flex-col justify-center px-6 pb-16`}>
        {/* STEP 1: Administrator Password */}
        {step === 1 && (
          <form onSubmit={(e) => void handleAuthSubmit(e)} className="space-y-6" noValidate>
            <div className="space-y-2">
              <div className="text-xs font-medium text-[var(--accent)]">Step 1 of {TOTAL_STEPS}</div>
              <h1 className="text-2xl font-semibold tracking-tight text-white">
                {authStatus.configured ? 'Sign in to continue setup' : 'Create administrator password'}
              </h1>
              <p className="text-sm leading-relaxed text-zinc-400">
                Protect your control panel before opening DNS and ingress ports.
              </p>
            </div>

            <div className="space-y-4">
              <div>
                <div className="flex items-center justify-between">
                  <label htmlFor="setup-password" className="block text-xs font-medium text-zinc-400">
                    {authStatus.configured ? 'Administrator password' : 'New administrator password'}
                  </label>
                  {!authStatus.configured && (
                    <button
                      type="button"
                      onClick={handleGeneratePassword}
                      className="inline-flex items-center gap-1 text-xs font-medium text-[var(--accent)] hover:underline"
                    >
                      <RefreshCw className="h-3 w-3" aria-hidden="true" />
                      Generate password
                    </button>
                  )}
                </div>
                <div className="relative mt-1.5">
                  <Lock className="pointer-events-none absolute left-3.5 top-3 h-4 w-4 text-zinc-400" aria-hidden="true" />
                  <input
                    id="setup-password"
                    type={showPassword ? 'text' : 'password'}
                    autoFocus
                    autoComplete={authStatus.configured ? 'current-password' : 'new-password'}
                    value={password}
                    onChange={(e) => setPassword(e.target.value)}
                    placeholder={authStatus.configured ? 'Enter password' : 'At least 6 characters'}
                    className="w-full rounded-lg border border-[#333333] bg-[#141414] py-2.5 pl-10 pr-10 text-sm text-white placeholder:text-zinc-500 focus:border-[var(--accent)] focus:outline-none"
                  />
                  <button
                    type="button"
                    onClick={() => setShowPassword((v) => !v)}
                    aria-label={showPassword ? 'Hide password' : 'Show password'}
                    className="absolute right-3 top-2.5 rounded p-0.5 text-zinc-400 hover:text-white"
                  >
                    {showPassword ? <EyeOff className="h-4 w-4" /> : <Eye className="h-4 w-4" />}
                  </button>
                </div>
              </div>

              {!authStatus.configured && (
                <div>
                  <label htmlFor="setup-confirm" className="block text-xs font-medium text-zinc-400">
                    Confirm password
                  </label>
                  <input
                    id="setup-confirm"
                    type={showPassword ? 'text' : 'password'}
                    autoComplete="new-password"
                    value={confirmPassword}
                    onChange={(e) => setConfirmPassword(e.target.value)}
                    placeholder="Repeat password"
                    className="mt-1.5 w-full rounded-lg border border-[#333333] bg-[#141414] px-3.5 py-2.5 text-sm text-white placeholder:text-zinc-500 focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>
              )}

              {authError && (
                <div className="rounded-lg border border-red-700/60 bg-red-950/40 px-3.5 py-2.5 text-xs text-red-300">
                  {authError}
                </div>
              )}
              {authNotice && (
                <div className="rounded-lg border border-emerald-700/60 bg-emerald-950/40 px-3.5 py-2.5 text-xs text-emerald-300">
                  {authNotice}
                </div>
              )}
            </div>

            <button
              type="submit"
              disabled={authSubmitting}
              className="w-full rounded-lg bg-[var(--accent)] py-2.5 text-sm font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-60"
            >
              {authSubmitting
                ? 'Saving...'
                : authStatus.configured
                  ? 'Sign in & continue'
                  : 'Set password & continue'}
            </button>
          </form>
        )}

        {/* STEP 2: Listen IP */}
        {step === 2 && (
          <div className="space-y-6">
            <div className="space-y-2">
              <div className="text-xs font-medium text-[var(--accent)]">Step 2 of {TOTAL_STEPS}</div>
              <h1 className="text-2xl font-semibold tracking-tight text-white">
                Which IP should Mendako listen on?
              </h1>
              <p className="text-sm leading-relaxed text-zinc-400">
                Choose the network interface binding for incoming DNS and encrypted traffic.
              </p>
            </div>

            <div className="space-y-2.5">
              {[
                {
                  ip: '::',
                  title: '::',
                  badge: 'Recommended',
                  desc: 'Dual-stack IPv4 & IPv6 on all interfaces',
                },
                {
                  ip: '0.0.0.0',
                  title: '0.0.0.0',
                  badge: null,
                  desc: 'IPv4 only across all interfaces',
                },
              ].map((opt) => {
                const active = listenAddress.trim() === opt.ip;
                return (
                  <button
                    key={opt.ip}
                    type="button"
                    onClick={() => setListenAddress(opt.ip)}
                    className={`flex w-full items-center justify-between rounded-lg border px-4 py-3 text-left transition ${
                      active
                        ? 'border-[var(--accent)] bg-[#1f2421]'
                        : 'border-[#2d2d2d] bg-transparent hover:border-[#444444]'
                    }`}
                  >
                    <div>
                      <div className="flex items-center gap-2">
                        <span className="font-mono text-sm font-semibold text-white">{opt.title}</span>
                        {opt.badge && (
                          <span className="rounded bg-[var(--accent)]/15 px-1.5 py-0.5 text-[10px] font-medium text-[var(--accent)]">
                            {opt.badge}
                          </span>
                        )}
                      </div>
                      <div className="mt-0.5 text-xs text-zinc-400">{opt.desc}</div>
                    </div>
                    <span
                      className={`flex h-4 w-4 items-center justify-center rounded-full ${
                        active
                          ? 'bg-[var(--accent)] text-[var(--accent-fg)]'
                          : 'border border-[#444444]'
                      }`}
                    >
                      {active && <Check className="h-2.5 w-2.5" strokeWidth={3} />}
                    </span>
                  </button>
                );
              })}

              <div className="pt-1">
                <label htmlFor="custom-ip" className="block text-xs font-medium text-zinc-400">
                  Or enter a custom bind address
                </label>
                <input
                  id="custom-ip"
                  type="text"
                  value={listenAddress}
                  onChange={(e) => setListenAddress(e.target.value)}
                  placeholder="e.g. 185.24.11.42 or ::"
                  className="mt-1.5 w-full rounded-lg border border-[#333333] bg-[#141414] px-3.5 py-2.5 font-mono text-sm text-white placeholder:text-zinc-500 focus:border-[var(--accent)] focus:outline-none"
                />
              </div>
            </div>

            <button
              type="button"
              onClick={() => setStep(3)}
              className="w-full rounded-lg bg-[var(--accent)] py-2.5 text-sm font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)]"
            >
              Continue
            </button>
          </div>
        )}

        {/* STEP 3: Plain DNS */}
        {step === 3 && (
          <div className="space-y-6">
            <div className="space-y-2">
              <div className="text-xs font-medium text-[var(--accent)]">Step 3 of {TOTAL_STEPS}</div>
              <h1 className="text-2xl font-semibold tracking-tight text-white">
                Serve Plain DNS (UDP &amp; TCP)?
              </h1>
              <p className="text-sm leading-relaxed text-zinc-400">
                Needed for standard LAN clients, routers, and authoritative NS glue records.
              </p>
            </div>

            <div className="space-y-2.5">
              {[
                {
                  enabled: true,
                  title: 'Yes, enable Plain DNS',
                  desc: 'Listen for unencrypted UDP & TCP queries',
                },
                {
                  enabled: false,
                  title: 'No, encrypted DNS only',
                  desc: 'Keep port 53 closed',
                },
              ].map((opt) => {
                const active = plainEnabled === opt.enabled;
                return (
                  <button
                    key={String(opt.enabled)}
                    type="button"
                    onClick={() => setPlainEnabled(opt.enabled)}
                    className={`flex w-full items-center justify-between rounded-lg border px-4 py-3 text-left transition ${
                      active
                        ? 'border-[var(--accent)] bg-[#1f2421]'
                        : 'border-[#2d2d2d] bg-transparent hover:border-[#444444]'
                    }`}
                  >
                    <div>
                      <div className="text-sm font-medium text-white">{opt.title}</div>
                      <div className="mt-0.5 text-xs text-zinc-400">{opt.desc}</div>
                    </div>
                    <span
                      className={`flex h-4 w-4 items-center justify-center rounded-full ${
                        active
                          ? 'bg-[var(--accent)] text-[var(--accent-fg)]'
                          : 'border border-[#444444]'
                      }`}
                    >
                      {active && <Check className="h-2.5 w-2.5" strokeWidth={3} />}
                    </span>
                  </button>
                );
              })}

              {plainEnabled && (
                <div className="pt-1">
                  <label htmlFor="plain-port" className="block text-xs font-medium text-zinc-400">
                    Port
                  </label>
                  <input
                    id="plain-port"
                    type="number"
                    value={plainPort}
                    onChange={(e) => setPlainPort(e.target.value)}
                    className="mt-1.5 w-32 rounded-lg border border-[#333333] bg-[#141414] px-3.5 py-2 font-mono text-sm text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>
              )}
            </div>

            <button
              type="button"
              onClick={() => setStep(4)}
              className="w-full rounded-lg bg-[var(--accent)] py-2.5 text-sm font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)]"
            >
              Continue
            </button>
          </div>
        )}

        {/* STEP 4: Encrypted DNS */}
        {step === 4 && (
          <div className="space-y-6">
            <div className="space-y-2">
              <div className="text-xs font-medium text-[var(--accent)]">Step 4 of {TOTAL_STEPS}</div>
              <h1 className="text-2xl font-semibold tracking-tight text-white">
                Enable Encrypted DNS?
              </h1>
              <p className="text-sm leading-relaxed text-zinc-400">
                If enabled, we will set up TLS certificates on the next step.
              </p>
            </div>

            <div className="grid grid-cols-2 gap-2.5">
              <button
                type="button"
                onClick={() => setEncryptedEnabled(true)}
                className={`rounded-lg border px-4 py-2.5 text-center text-sm font-medium transition ${
                  encryptedEnabled
                    ? 'border-[var(--accent)] bg-[#1f2421] text-white'
                    : 'border-[#2d2d2d] bg-transparent text-zinc-400 hover:border-[#444444] hover:text-white'
                }`}
              >
                Yes, enable
              </button>
              <button
                type="button"
                onClick={() => setEncryptedEnabled(false)}
                className={`rounded-lg border px-4 py-2.5 text-center text-sm font-medium transition ${
                  !encryptedEnabled
                    ? 'border-[var(--accent)] bg-[#1f2421] text-white'
                    : 'border-[#2d2d2d] bg-transparent text-zinc-400 hover:border-[#444444] hover:text-white'
                }`}
              >
                No, skip certs
              </button>
            </div>

            {encryptedEnabled && (
              <div className="space-y-2.5">
                <div className="text-xs font-medium text-zinc-400">Select protocols to expose</div>

                <label className="flex cursor-pointer items-center justify-between gap-3 rounded-lg border border-[#2d2d2d] bg-[#141414] px-4 py-3 transition hover:border-[#444444]">
                  <div className="flex items-center gap-3">
                    <input
                      type="checkbox"
                      checked={dotEnabled}
                      onChange={(e) => setDotEnabled(e.target.checked)}
                      className="h-4 w-4 accent-[var(--accent)]"
                    />
                    <div>
                      <div className="text-sm font-medium text-white">DNS-over-TLS (DoT)</div>
                      <div className="text-xs text-zinc-400">Android Private DNS &amp; routers</div>
                    </div>
                  </div>
                  <input
                    type="number"
                    value={dotPort}
                    onChange={(e) => setDotPort(e.target.value)}
                    className="w-16 rounded border border-[#333333] bg-[#181818] px-2 py-1 text-right font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </label>

                <label className="flex cursor-pointer items-center justify-between gap-3 rounded-lg border border-[#2d2d2d] bg-[#141414] px-4 py-3 transition hover:border-[#444444]">
                  <div className="flex items-center gap-3">
                    <input
                      type="checkbox"
                      checked={doqEnabled}
                      onChange={(e) => setDoqEnabled(e.target.checked)}
                      className="h-4 w-4 accent-[var(--accent)]"
                    />
                    <div>
                      <div className="text-sm font-medium text-white">DNS-over-QUIC (DoQ)</div>
                      <div className="text-xs text-zinc-400">0-RTT encrypted UDP</div>
                    </div>
                  </div>
                  <input
                    type="number"
                    value={doqPort}
                    onChange={(e) => setDoqPort(e.target.value)}
                    className="w-16 rounded border border-[#333333] bg-[#181818] px-2 py-1 text-right font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  />
                </label>

                <label className="flex cursor-pointer items-center justify-between gap-3 rounded-lg border border-[#2d2d2d] bg-[#141414] px-4 py-3 transition hover:border-[#444444]">
                  <div className="flex items-center gap-3">
                    <input
                      type="checkbox"
                      checked={dohEnabled}
                      onChange={(e) => setDohEnabled(e.target.checked)}
                      className="h-4 w-4 accent-[var(--accent)]"
                    />
                    <div>
                      <div className="text-sm font-medium text-white">DNS-over-HTTPS (DoH)</div>
                      <div className="text-xs text-zinc-400">
                        Browsers &amp; <span className="font-mono text-zinc-300">/dns-query</span>
                      </div>
                    </div>
                  </div>
                  <span className="font-mono text-xs text-zinc-400">:443</span>
                </label>
              </div>
            )}

            {transportError && (
              <div className="rounded-lg border border-red-700/60 bg-red-950/40 px-3.5 py-2.5 text-xs text-red-300">
                {transportError}
              </div>
            )}

            <button
              type="button"
              disabled={savingTransports}
              onClick={() => void handleSaveTransportsAndContinue()}
              className="w-full rounded-lg bg-[var(--accent)] py-2.5 text-sm font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-60"
            >
              {savingTransports
                ? 'Saving listeners...'
                : encryptedEnabled
                  ? 'Continue to Domain & Certs'
                  : 'Skip to Domain & Zone'}
            </button>
          </div>
        )}

        {/* STEP 5: Domain, Authoritative Zone & Certificates */}
        {step === 5 && (
          <div className="space-y-5">
            <div className="space-y-2">
              <div className="text-xs font-medium text-[var(--accent)]">Step 5 of {TOTAL_STEPS}</div>
              <h1 className="text-2xl font-semibold tracking-tight text-white">
                Domain, Zone &amp; TLS Certificates
              </h1>
              <p className="text-sm leading-relaxed text-zinc-400">
                Create the authoritative zone bound to your host NIC and issue Let&apos;s Encrypt certificates
                {detectedIps.primaryIpv4 ? (
                  <>
                    {' '}
                    (plus public IP <span className="font-mono text-zinc-200">{detectedIps.primaryIpv4}</span>)
                  </>
                ) : null}{' '}
                for DoT, DoQ, and DoH in one step.
              </p>
            </div>

            <div className="space-y-4">
              <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                <div>
                  <label htmlFor="cert-domain" className="block text-xs font-medium text-zinc-400">
                    Your domain name
                  </label>
                  <input
                    id="cert-domain"
                    type="text"
                    value={dohDomain}
                    onChange={(e) => setDohDomain(e.target.value)}
                    placeholder="e.g. dns.example.com"
                    className="mt-1.5 w-full rounded-lg border border-[#333333] bg-[#141414] px-3 py-2 font-mono text-xs text-white placeholder:text-zinc-500 focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>
                <div>
                  <label htmlFor="zone-iface" className="block text-xs font-medium text-zinc-400">
                    Interface binding
                  </label>
                  <select
                    id="zone-iface"
                    value={zoneInterface}
                    onChange={(e) => setZoneInterface(e.target.value)}
                    className="mt-1.5 w-full rounded-lg border border-[#333333] bg-[#141414] px-3 py-2 font-mono text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  >
                    <option value="auto">auto (Primary public NIC)</option>
                    <option value="public">public (All public IPs)</option>
                    {interfaceOptions.map((nic) => (
                      <option key={nic.name} value={nic.name}>
                        {nic.name}
                        {nic.ips[0] ? ` (${nic.ips[0]})` : ''}
                      </option>
                    ))}
                  </select>
                </div>
              </div>

              <p className="-mt-2 text-xs leading-relaxed text-zinc-400">
                Don&apos;t have a domain yet? You can get a free subdomain on{' '}
                <a
                  href="https://www.duckdns.org"
                  target="_blank"
                  rel="noopener noreferrer"
                  className="text-[var(--accent)] hover:underline"
                >
                  DuckDNS
                </a>{' '}
                or{' '}
                <a
                  href="https://freedns.afraid.org"
                  target="_blank"
                  rel="noopener noreferrer"
                  className="text-[var(--accent)] hover:underline"
                >
                  FreeDNS
                </a>
                .
              </p>

              <label className="flex cursor-pointer items-center gap-2.5 text-xs text-zinc-300">
                <input
                  type="checkbox"
                  checked={includeWildcard}
                  onChange={(e) => setIncludeWildcard(e.target.checked)}
                  className="h-4 w-4 accent-[var(--accent)]"
                />
                <span>
                  Include wildcard{' '}
                  <code className="font-mono text-white">*.{cleanDomain || 'dns.example.com'}</code> (DNS-01)
                </span>
              </label>

              {cleanDomain && (
                <>
                  <div className="border-b border-t border-[#2b2b2b] py-3 font-mono text-[11px]">
                    <div className="mb-2 flex items-center justify-between font-sans text-xs text-zinc-400">
                      <span>Zone records to create</span>
                      <span className="text-[11px] text-emerald-300">Dynamic NIC sync</span>
                    </div>
                    <div className="space-y-1 text-zinc-200">
                      <div className="flex justify-between">
                        <span>@ · NS</span>
                        <span className="text-zinc-400">{delegationNsHost}</span>
                      </div>
                      {selectedNicCaps.hasV4 && (
                        <div className="flex justify-between">
                          <span>
                            @ · <span className="text-emerald-300">InterfaceA</span>
                          </span>
                          <span className="text-zinc-400">{zoneInterface}</span>
                        </div>
                      )}
                      {selectedNicCaps.hasV6 && (
                        <div className="flex justify-between">
                          <span>
                            @ · <span className="text-emerald-300">InterfaceAAAA</span>
                          </span>
                          <span className="text-zinc-400">{zoneInterface}</span>
                        </div>
                      )}
                      <div className="flex justify-between">
                        <span>
                          * ·{' '}
                          <span className="text-emerald-300">
                            {selectedNicCaps.hasV4 && selectedNicCaps.hasV6
                              ? 'InterfaceA / AAAA'
                              : selectedNicCaps.hasV6
                                ? 'InterfaceAAAA'
                                : 'InterfaceA'}
                          </span>
                        </span>
                        <span className="text-zinc-400">{zoneInterface}</span>
                      </div>
                    </div>
                  </div>

                  <div>
                    <div className="mb-1.5 flex items-center justify-between">
                      <span className="text-xs font-medium text-zinc-400">
                        Add at your registrar (DNS-only)
                      </span>
                      <button
                        type="button"
                        onClick={() => {
                          if (navigator.clipboard) {
                            navigator.clipboard.writeText(registrarGlueSnippet).catch(() => {});
                          }
                          setCopiedGlue(true);
                          window.setTimeout(() => setCopiedGlue(false), 1500);
                        }}
                        className="text-xs font-medium text-[var(--accent)] hover:underline"
                      >
                        {copiedGlue ? 'Copied' : 'Copy records'}
                      </button>
                    </div>
                    <pre className="overflow-x-auto rounded-lg border border-[#2d2d2d] bg-[#141414] p-3 font-mono text-[11px] leading-relaxed text-zinc-300">
                      {registrarGlueSnippet}
                    </pre>
                  </div>
                </>
              )}

              <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                <div>
                  <label htmlFor="acme-email" className="block text-xs font-medium text-zinc-400">
                    Contact email
                  </label>
                  <input
                    id="acme-email"
                    type="email"
                    value={acmeEmail}
                    onChange={(e) => setAcmeEmail(e.target.value)}
                    placeholder="admin@example.com"
                    className="mt-1.5 w-full rounded-lg border border-[#333333] bg-[#141414] px-3 py-2 text-xs text-white placeholder:text-zinc-500 focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>
                <div>
                  <label htmlFor="acme-env" className="block text-xs font-medium text-zinc-400">
                    ACME CA
                  </label>
                  <select
                    id="acme-env"
                    value={acmeEnvironment}
                    onChange={(e) => setAcmeEnvironment(e.target.value as 'production' | 'staging')}
                    className="mt-1.5 w-full rounded-lg border border-[#333333] bg-[#141414] px-3 py-2 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
                  >
                    <option value="production">Production</option>
                    <option value="staging">Staging (test)</option>
                  </select>
                </div>
              </div>

              {certStatus && (
                <div
                  className={`rounded-lg border px-3.5 py-2.5 text-xs ${
                    certStatus.ok
                      ? 'border-emerald-700/60 bg-emerald-950/40 text-emerald-300'
                      : 'border-red-700/60 bg-red-950/40 text-red-300'
                  }`}
                >
                  {certStatus.text}
                </div>
              )}
            </div>

            <div className="space-y-2.5">
              <button
                type="button"
                disabled={issuingCerts}
                onClick={() => void handleIssueCertificates()}
                className="w-full rounded-lg bg-[var(--accent)] py-2.5 text-sm font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-60"
              >
                {issuingCerts ? 'Working...' : cleanDomain ? 'Create Zone, Issue Certs & Continue' : 'Issue IP Certificate & Continue'}
              </button>
              <div className="flex items-center justify-center gap-5 text-xs text-zinc-400">
                {cleanDomain && (
                  <>
                    <button
                      type="button"
                      disabled={issuingCerts}
                      onClick={() => void handleCreateZoneOnly()}
                      className="transition hover:text-white disabled:opacity-50"
                    >
                      Create zone only
                    </button>
                    <span className="text-[#333333]">·</span>
                  </>
                )}
                <button
                  type="button"
                  onClick={() => setStep(6)}
                  className="transition hover:text-white"
                >
                  Skip for now
                </button>
              </div>
            </div>
          </div>
        )}

        {/* STEP 6: Finish */}
        {step === 6 && (
          <div className="space-y-6">
            <div className="space-y-3">
              <div className="flex h-11 w-11 items-center justify-center rounded-full bg-[var(--accent)]/15 text-[var(--accent)]">
                <Check className="h-5 w-5" strokeWidth={2.4} />
              </div>
              <h1 className="text-2xl font-semibold tracking-tight text-white">
                You&apos;re all set
              </h1>
              <p className="text-sm leading-relaxed text-zinc-400">
                Mendako is configured and listening for DNS and encrypted traffic.
              </p>
            </div>

            <div className="divide-y divide-[#2b2b2b] border-b border-t border-[#2b2b2b] text-xs">
              <div className="flex items-center justify-between py-2.5">
                <span className="text-zinc-400">Listen binding</span>
                <span className="font-mono text-white">{listenAddress || '::'}</span>
              </div>
              <div className="flex items-center justify-between py-2.5">
                <span className="text-zinc-400">Plain DNS</span>
                <span className="font-mono text-white">
                  {plainEnabled ? `${plainPort || '53'} / udp+tcp` : 'Disabled'}
                </span>
              </div>
              <div className="flex items-center justify-between py-2.5">
                <span className="text-zinc-400">Encrypted DNS</span>
                <span className="font-mono text-white">
                  {encryptedEnabled && activeEncryptedSummary ? activeEncryptedSummary : 'Disabled'}
                </span>
              </div>
              {cleanDomain && encryptedEnabled && dohEnabled && (
                <div className="flex items-center justify-between gap-3 py-2.5">
                  <span className="shrink-0 text-zinc-400">DoH endpoint</span>
                  <span className="truncate font-mono text-[var(--accent)]">
                    https://{cleanDomain}/dns-query
                  </span>
                </div>
              )}
              <div className="flex items-center justify-between py-2.5">
                <span className="text-zinc-400">Authoritative zone</span>
                <span className="font-mono text-white">
                  {zoneCreated && cleanDomain
                    ? `${cleanDomain} (${zoneInterface})`
                    : 'Not created yet'}
                </span>
              </div>
            </div>

            <div className="space-y-3">
              <button
                type="button"
                disabled={completing}
                onClick={() => void finishWizard('/main')}
                className="w-full rounded-lg bg-[var(--accent)] py-2.5 text-sm font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-60"
              >
                {completing ? 'Opening dashboard...' : 'Go to Dashboard'}
              </button>
              <div className="flex items-center justify-center gap-5 text-xs text-zinc-400">
                <button
                  type="button"
                  onClick={() => void finishWizard('/dnspipeline')}
                  className="hover:text-white"
                >
                  Open DNS Pipeline
                </button>
                <span className="text-[#333333]">·</span>
                <button
                  type="button"
                  onClick={() => void finishWizard('/settings')}
                  className="hover:text-white"
                >
                  Open Settings
                </button>
              </div>
            </div>
          </div>
        )}
      </main>
    </div>
  );
}
