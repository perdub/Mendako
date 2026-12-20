import { useEffect, useMemo, useState } from 'react';
import { api, type CertificatesOverview, type DnsZoneDto, type ServiceStatus } from '../api/client';

interface CertificatesPageProps {
  onCertificatesChanged: () => Promise<void>;
}

function getCertOriginBadge(environment?: string | null, challengeType?: string | null): {
  label: string;
  className: string;
} {
  const env = (environment ?? '').trim().toLowerCase();
  const ch = (challengeType ?? '').trim().toLowerCase();

  if (ch === 'self-signed' || env === 'self-signed' || env === 'selfsigned') {
    return {
      label: 'Self-signed',
      className: 'border-zinc-600/60 bg-zinc-700/30 text-zinc-300',
    };
  }
  if (ch === 'manual' || ch === 'import' || env === 'manual' || env === 'imported') {
    return {
      label: 'Imported',
      className: 'border-sky-600/50 bg-sky-500/15 text-sky-300',
    };
  }
  if (env === 'staging') {
    return {
      label: 'Staging',
      className: 'border-amber-600/50 bg-amber-500/15 text-amber-300',
    };
  }
  if (env === 'production' || env === 'prod') {
    return {
      label: 'Production',
      className: 'border-emerald-600/50 bg-emerald-500/15 text-emerald-300',
    };
  }
  return {
    label: environment || 'Unknown',
    className: 'border-zinc-600/60 bg-zinc-700/30 text-zinc-400',
  };
}

export function CertificatesPage({ onCertificatesChanged }: CertificatesPageProps) {
  const [certsOverview, setCertsOverview] = useState<CertificatesOverview | null>(null);
  const [dnsZones, setDnsZones] = useState<DnsZoneDto[]>([]);
  const [serviceStatus, setServiceStatus] = useState<ServiceStatus | null>(null);
  const [acmeEnabled, setAcmeEnabled] = useState(true);
  const [acmeEnvironment, setAcmeEnvironment] = useState('production');
  const [acmeChallenge, setAcmeChallenge] = useState('http-01');
  const [acmeEmail, setAcmeEmail] = useState('');
  const [acmeTargetMode, setAcmeTargetMode] = useState('auto');
  const [acmeManualText, setAcmeManualText] = useState('');
  const [issueDomain, setIssueDomain] = useState('');
  const [issueAutoRenew, setIssueAutoRenew] = useState(true);
  const [issueSetAsAdmin, setIssueSetAsAdmin] = useState(true);
  const [acmeBusy, setAcmeBusy] = useState(false);
  const [acmeMessage, setAcmeMessage] = useState<{ ok: boolean; text: string } | null>(null);

  const [importDomain, setImportDomain] = useState('');
  const [importPfx, setImportPfx] = useState('');
  const [importPassword, setImportPassword] = useState('');
  const [importSetAsAdmin, setImportSetAsAdmin] = useState(false);
  const [importBusy, setImportBusy] = useState(false);
  const [importMessage, setImportMessage] = useState<{ ok: boolean; text: string } | null>(null);

  const applyCertsOverview = (next: CertificatesOverview) => {
    setCertsOverview(next);
    setAcmeEnabled(next.acme.enabled);
    setAcmeEnvironment(next.acme.environment);
    setAcmeChallenge(next.acme.challengeType);
    setAcmeEmail(next.acme.email ?? '');
    setAcmeTargetMode(next.acme.targetMode);
    setAcmeManualText(next.acme.manualIdentifiers.join('\n'));
  };

  useEffect(() => {
    void api
      .getCertificates()
      .then(applyCertsOverview)
      .catch(() => {
        // Ignore initial load errors
      });
    void api
      .getDnsZones()
      .then(setDnsZones)
      .catch(() => {
        // Ignore initial load errors
      });
    void api
      .getStatus()
      .then(setServiceStatus)
      .catch(() => {
        // Ignore initial load errors
      });
  }, []);

  const identifierSuggestions = useMemo(() => {
    const items: { value: string; label: string }[] = [];
    const seen = new Set<string>();
    const add = (value: string, label: string) => {
      const clean = value.trim();
      if (!clean || seen.has(clean.toLowerCase())) return;
      seen.add(clean.toLowerCase());
      items.push({ value: clean, label });
    };

    for (const ip of certsOverview?.detectedPublicIps ?? []) {
      add(ip, `${ip} (public IP)`);
    }

    for (const iface of serviceStatus?.interfaces ?? []) {
      for (const addr of iface.addresses) {
        if (addr.scope === 'loopback' || addr.scope === 'link-local') continue;
        add(addr.address, `${addr.address} (${iface.name})`);
      }
    }

    for (const zone of dnsZones) {
      add(`${zone.name}, *.${zone.name}`, `${zone.name} + *.${zone.name} (zone + wildcard)`);
      add(zone.name, `${zone.name} (zone)`);
      add(`*.${zone.name}`, `*.${zone.name} (wildcard)`);
      for (const rec of zone.records) {
        if (!rec.enabled || rec.name === '*' || rec.name.startsWith('*.')) continue;
        const fqdn = rec.name === '@' ? zone.name : `${rec.name}.${zone.name}`;
        add(fqdn, fqdn);
      }
    }

    return items;
  }, [certsOverview, dnsZones, serviceStatus]);

  const selectedIdentifiers = useMemo(
    () =>
      issueDomain
        .split(/[\s,;]+/)
        .map((s) => s.trim())
        .filter(Boolean),
    [issueDomain],
  );

  const toggleIdentifier = (value: string) => {
    const tokensToToggle = value
      .split(/[\s,;]+/)
      .map((s) => s.trim())
      .filter(Boolean);
    if (tokensToToggle.length === 0) return;

    const current = [...selectedIdentifiers];
    const allPresent = tokensToToggle.every((tok) =>
      current.some((c) => c.toLowerCase() === tok.toLowerCase()),
    );

    if (allPresent) {
      const filtered = current.filter(
        (c) => !tokensToToggle.some((tok) => tok.toLowerCase() === c.toLowerCase()),
      );
      setIssueDomain(filtered.join(', '));
      return;
    }

    for (const tok of tokensToToggle) {
      if (!current.some((c) => c.toLowerCase() === tok.toLowerCase())) {
        current.push(tok);
      }
    }
    setIssueDomain(current.join(', '));
  };

  const handleSelectAdminCert = async (certificateId: string) => {
    if (!certificateId) return;
    setAcmeBusy(true);
    setAcmeMessage(null);
    try {
      const updated = await api.setAdminCertificate(certificateId);
      applyCertsOverview(updated);
      setAcmeMessage({ ok: true, text: 'Admin certificate updated.' });
      await onCertificatesChanged();
    } catch (err) {
      setAcmeMessage({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to update admin certificate.',
      });
    } finally {
      setAcmeBusy(false);
    }
  };

  const handleSaveAcmeConfig = async () => {
    setAcmeBusy(true);
    setAcmeMessage(null);
    try {
      const updated = await api.saveAcmeConfig({
        enabled: acmeEnabled,
        environment: acmeEnvironment,
        challengeType: acmeChallenge,
        email: acmeEmail.trim() || null,
        targetMode: acmeTargetMode,
        manualIdentifiers: acmeManualText
          .split(/[\n,]+/)
          .map((s) => s.trim())
          .filter(Boolean),
      });
      applyCertsOverview(updated);
      setAcmeMessage({ ok: true, text: 'ACME defaults saved.' });
      await onCertificatesChanged();
    } catch (err) {
      setAcmeMessage({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save ACME settings.',
      });
    } finally {
      setAcmeBusy(false);
    }
  };

  const handleIssueAcme = async () => {
    setAcmeBusy(true);
    setAcmeMessage(null);
    try {
      const updated = await api.issueAcmeCertificate({
        domain: issueDomain.trim() || null,
        environment: acmeEnvironment,
        challengeType: acmeChallenge,
        email: acmeEmail.trim() || null,
        autoRenew: issueAutoRenew,
        setAsAdmin: issueSetAsAdmin,
      });
      applyCertsOverview(updated);
      setIssueDomain('');
      setAcmeMessage({ ok: true, text: 'Certificate issued and stored (encrypted PFX).' });
      await onCertificatesChanged();
    } catch (err) {
      setAcmeMessage({
        ok: false,
        text: err instanceof Error ? err.message : 'ACME certificate issuance failed.',
      });
    } finally {
      setAcmeBusy(false);
    }
  };

  const handleRenewCert = async (id: string) => {
    setAcmeBusy(true);
    setAcmeMessage(null);
    try {
      const updated = await api.renewCertificate(id);
      applyCertsOverview(updated);
      setAcmeMessage({ ok: true, text: 'Certificate renewed.' });
      await onCertificatesChanged();
    } catch (err) {
      setAcmeMessage({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to renew certificate.',
      });
    } finally {
      setAcmeBusy(false);
    }
  };

  const handleDeleteCert = async (id: string) => {
    setAcmeBusy(true);
    setAcmeMessage(null);
    try {
      const updated = await api.deleteCertificate(id);
      applyCertsOverview(updated);
      setAcmeMessage({ ok: true, text: 'Certificate deleted.' });
      await onCertificatesChanged();
    } catch (err) {
      setAcmeMessage({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete certificate.',
      });
    } finally {
      setAcmeBusy(false);
    }
  };

  const handlePfxFileUpload = async (file: File | undefined) => {
    if (!file) return;
    const buffer = await file.arrayBuffer();
    const bytes = new Uint8Array(buffer);
    let binary = '';
    for (let i = 0; i < bytes.length; i++) {
      binary += String.fromCharCode(bytes[i]);
    }
    setImportPfx(btoa(binary));
    setImportMessage({
      ok: true,
      text: `Loaded '${file.name}' (${bytes.length} bytes). Click Import PFX to save.`,
    });
  };

  const handleImportCertificate = async () => {
    setImportBusy(true);
    setImportMessage(null);
    try {
      const updated = await api.importCertificate({
        domain: importDomain.trim(),
        pem: importPfx.trim(),
        password: importPassword || null,
        setAsAdmin: importSetAsAdmin,
      });
      applyCertsOverview(updated);
      setImportDomain('');
      setImportPfx('');
      setImportPassword('');
      setImportMessage({ ok: true, text: 'PFX certificate encrypted and imported into database.' });
      await onCertificatesChanged();
    } catch (err) {
      setImportMessage({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to import PFX certificate.',
      });
    } finally {
      setImportBusy(false);
    }
  };

  return (
    <main className="min-h-0 flex-1 overflow-y-auto bg-[#1e1e1e]">
      <div className="mx-auto max-w-3xl space-y-6 px-6 py-6">
        <div className="border-b border-[#2a2a2a] pb-4">
          <h1 className="text-lg font-semibold text-white">TLS &amp; ACME Certificates</h1>
          <p className="mt-1 text-xs text-zinc-400">
            All valid password-protected PFX certificates in the database are served automatically
            for DoH via SNI (including <code className="text-zinc-300">*.domain</code> wildcards).
            The PFX encryption secret is stored separately from the database.
          </p>
        </div>

        {/* Admin certificate selector */}
        <section className="rounded border border-[#2a2a2a] bg-[#1b1b1b] p-5">
          <label className="block text-xs font-medium text-zinc-200">
            Admin &amp; default certificate
          </label>
          <p className="mt-0.5 text-xs text-zinc-400">
            Used for the web admin panel and when a TLS client connects without SNI (e.g. raw IP).
          </p>
          <select
            value={certsOverview?.adminCertificateId ?? ''}
            onChange={(e) => void handleSelectAdminCert(e.target.value)}
            disabled={acmeBusy || !certsOverview?.certificates.length}
            className="mt-2.5 w-full rounded border border-[#363636] bg-[#1e1e1e] px-3 py-1.5 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
          >
            {certsOverview?.certificates.map((cert) => {
              const badge = getCertOriginBadge(cert.environment, cert.challengeType);
              return (
                <option key={cert.id} value={cert.id}>
                  {cert.domain || cert.id} [{badge.label} · {cert.challengeType}] · expires{' '}
                  {new Date(cert.expiresAtUtc).toLocaleDateString()}
                </option>
              );
            })}
          </select>
          {certsOverview?.lastAcmeError && (
            <div className="mt-2 text-xs text-red-400">
              Last ACME error: {certsOverview.lastAcmeError}
            </div>
          )}
        </section>

        {/* Stored certificates list */}
        <section className="rounded border border-[#2a2a2a] bg-[#1b1b1b] p-5">
          <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#2a2a2a] pb-3">
            <h2 className="text-sm font-medium text-white">
              Stored Certificates ({certsOverview?.certificates.length ?? 0})
            </h2>
            <span className="text-[11px] text-zinc-500">
              Detected public IPs:{' '}
              {certsOverview?.detectedPublicIps.length
                ? certsOverview.detectedPublicIps.join(', ')
                : 'none'}
            </span>
          </div>

          <div className="mt-4 space-y-2.5">
            {certsOverview?.certificates.map((cert) => {
              const originBadge = getCertOriginBadge(cert.environment, cert.challengeType);
              return (
              <div
                key={cert.id}
                className={`rounded border bg-[#181818] p-3.5 text-xs ${
                  cert.isAdminCertificate ? 'border-[var(--accent)]/60' : 'border-[#2b2b2b]'
                }`}
              >
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div className="flex flex-wrap items-center gap-2">
                    <span className="font-mono font-medium text-zinc-100">
                      {cert.domain || '(unnamed)'}
                    </span>
                    <span
                      className={`rounded border px-1.5 py-0.5 text-[10px] font-medium ${originBadge.className}`}
                    >
                      {originBadge.label}
                    </span>
                    <span className="text-[11px] text-zinc-400">
                      {cert.challengeType} · PFX · {cert.algorithm}
                    </span>
                    {cert.isAdminCertificate && (
                      <span className="text-[11px] font-medium text-[var(--accent)]">
                        Admin default
                      </span>
                    )}
                  </div>

                  <div className="flex items-center gap-2">
                    {!cert.isAdminCertificate && (
                      <button
                        type="button"
                        onClick={() => void handleSelectAdminCert(cert.id)}
                        disabled={acmeBusy}
                        className="rounded border border-[#363636] px-2.5 py-1 text-[11px] text-zinc-300 hover:border-[var(--accent)] hover:text-white disabled:opacity-50"
                      >
                        Use for Admin
                      </button>
                    )}
                    {cert.challengeType === 'http-01' && (
                      <button
                        type="button"
                        onClick={() => void handleRenewCert(cert.id)}
                        disabled={acmeBusy}
                        className="rounded border border-[#363636] px-2.5 py-1 text-[11px] text-zinc-300 hover:border-[var(--accent)] hover:text-white disabled:opacity-50"
                      >
                        Renew
                      </button>
                    )}
                    <button
                      type="button"
                      onClick={() => void handleDeleteCert(cert.id)}
                      disabled={acmeBusy}
                      className="rounded border border-red-900/50 px-2.5 py-1 text-[11px] text-red-300 hover:bg-red-950/40 disabled:opacity-50"
                    >
                      Delete
                    </button>
                  </div>
                </div>

                <div className="mt-2 flex flex-wrap gap-x-4 gap-y-1 text-[11px] text-zinc-400">
                  <span>Issued: {new Date(cert.issuedAtUtc).toLocaleString()}</span>
                  <span>Expires: {new Date(cert.expiresAtUtc).toLocaleString()}</span>
                  <span>Auto-renew: {cert.autoRenew ? 'yes' : 'no'}</span>
                </div>
                {cert.subjectAlternativeNames.length > 0 && (
                  <div className="mt-1 font-mono text-[11px] text-zinc-500">
                    SANs: {cert.subjectAlternativeNames.join(', ')}
                  </div>
                )}
              </div>
              );
            })}
          </div>
        </section>

        {/* Issue ACME certificate */}
        <section className="space-y-4 rounded border border-[#2a2a2a] bg-[#1b1b1b] p-5">
          <h2 className="text-sm font-medium text-white">Issue ACME Certificate</h2>

          <label className="flex cursor-pointer items-start gap-3">
            <input
              type="checkbox"
              checked={acmeEnabled}
              onChange={(e) => setAcmeEnabled(e.target.checked)}
              className="mt-0.5 h-4 w-4 accent-[var(--accent)]"
            />
            <div>
              <div className="text-xs font-medium text-zinc-200">
                Auto-issue public IP certificate on startup
              </div>
              <div className="mt-0.5 text-xs text-zinc-400">
                Automatically obtains a short-lived IP certificate on port 80 when public IPs are
                detected, falling back to self-signed otherwise.
              </div>
            </div>
          </label>

          <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
            <div>
              <label className="block text-xs font-medium text-zinc-200">
                Domains / IPs (SANs, comma-separated)
              </label>
              <input
                type="text"
                list="acme-identifier-suggestions"
                value={issueDomain}
                onChange={(e) => setIssueDomain(e.target.value)}
                placeholder={
                  certsOverview?.detectedPublicIps.join(', ') || 'Auto public IPv4/IPv6 or domain.com, *.domain.com'
                }
                className="mt-1.5 w-full rounded border border-[#363636] bg-[#1e1e1e] px-3 py-1.5 font-mono text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
              />
              {selectedIdentifiers.length > 0 && (
                <div className="mt-2 flex flex-wrap items-center gap-1.5">
                  {selectedIdentifiers.map((san) => (
                    <span
                      key={san}
                      className="inline-flex items-center gap-1 rounded border border-[var(--accent)]/60 bg-[var(--accent)]/15 px-2 py-0.5 font-mono text-[10px] text-white"
                    >
                      {san}
                      <button
                        type="button"
                        onClick={() => toggleIdentifier(san)}
                        className="ml-0.5 text-zinc-300 hover:text-white"
                        title={`Remove ${san}`}
                      >
                        ×
                      </button>
                    </span>
                  ))}
                  <button
                    type="button"
                    onClick={() => setIssueDomain('')}
                    className="text-[10px] text-zinc-500 hover:text-zinc-200"
                  >
                    Clear
                  </button>
                </div>
              )}
              <datalist id="acme-identifier-suggestions">
                {identifierSuggestions.map((item) => (
                  <option key={item.value} value={item.value} label={item.label} />
                ))}
              </datalist>
              {identifierSuggestions.length > 0 && (
                <div className="mt-2 flex flex-wrap gap-1.5">
                  {identifierSuggestions.slice(0, 12).map((item) => {
                    const itemTokens = item.value
                      .split(/[\s,;]+/)
                      .map((s) => s.trim())
                      .filter(Boolean);
                    const active =
                      itemTokens.length > 0
                      && itemTokens.every((tok) =>
                        selectedIdentifiers.some((c) => c.toLowerCase() === tok.toLowerCase()),
                      );
                    return (
                      <button
                        key={item.value}
                        type="button"
                        onClick={() => toggleIdentifier(item.value)}
                        className={`rounded border px-2 py-0.5 font-mono text-[10px] transition ${
                          active
                            ? 'border-[var(--accent)] bg-[var(--accent)]/20 text-white'
                            : 'border-[#3c3c3c] bg-[#161616] text-zinc-400 hover:border-[var(--accent)] hover:text-white'
                        }`}
                        title={`Click to ${active ? 'remove' : 'add'}: ${item.label}`}
                      >
                        {active ? '✓ ' : '+ '}{item.value}
                      </button>
                    );
                  })}
                </div>
              )}
            </div>

            <div>
              <label className="block text-xs font-medium text-zinc-200">ACME Server</label>
              <select
                value={acmeEnvironment}
                onChange={(e) => setAcmeEnvironment(e.target.value)}
                className="mt-1.5 w-full rounded border border-[#363636] bg-[#1e1e1e] px-3 py-1.5 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
              >
                <option value="production">Let&apos;s Encrypt Production</option>
                <option value="staging">Let&apos;s Encrypt Staging (test)</option>
              </select>
            </div>
          </div>

          <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
            <div>
              <label className="block text-xs font-medium text-zinc-200">Challenge Type</label>
              <select
                value={acmeChallenge}
                onChange={(e) => setAcmeChallenge(e.target.value)}
                className="mt-1.5 w-full rounded border border-[#363636] bg-[#1e1e1e] px-3 py-1.5 text-xs text-white focus:border-[var(--accent)] focus:outline-none"
              >
                <option value="http-01">HTTP-01 (port 80)</option>
                <option value="dns-01">
                  DNS-01 (authoritative DNS zones)
                </option>
              </select>
            </div>

            <div>
              <label className="block text-xs font-medium text-zinc-200">
                ACME Account Email (optional)
              </label>
              <input
                type="email"
                value={acmeEmail}
                onChange={(e) => setAcmeEmail(e.target.value)}
                placeholder="admin@example.com"
                className="mt-1.5 w-full rounded border border-[#363636] bg-[#1e1e1e] px-3 py-1.5 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
              />
            </div>
          </div>

          <div className="flex flex-wrap gap-5 text-xs text-zinc-300">
            <label className="flex cursor-pointer items-center gap-2">
              <input
                type="checkbox"
                checked={issueAutoRenew}
                onChange={(e) => setIssueAutoRenew(e.target.checked)}
                className="h-4 w-4 accent-[var(--accent)]"
              />
              Auto-renew
            </label>
            <label className="flex cursor-pointer items-center gap-2">
              <input
                type="checkbox"
                checked={issueSetAsAdmin}
                onChange={(e) => setIssueSetAsAdmin(e.target.checked)}
                className="h-4 w-4 accent-[var(--accent)]"
              />
              Set as Admin certificate
            </label>
          </div>

          <div className="flex flex-wrap items-center gap-2.5 pt-1">
            <button
              type="button"
              onClick={() => void handleSaveAcmeConfig()}
              disabled={acmeBusy}
              className="rounded border border-[#363636] px-3.5 py-1.5 text-xs text-zinc-200 transition hover:border-[var(--accent)] hover:text-white disabled:opacity-50"
            >
              Save ACME defaults
            </button>
            <button
              type="button"
              onClick={() => void handleIssueAcme()}
              disabled={acmeBusy}
              className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
            >
              {acmeBusy ? 'Working...' : 'Issue certificate'}
            </button>
            {acmeMessage && (
              <span className={`text-xs ${acmeMessage.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                {acmeMessage.text}
              </span>
            )}
          </div>
        </section>

        {/* Import PFX certificate */}
        <section className="space-y-4 rounded border border-[#2a2a2a] bg-[#1b1b1b] p-5">
          <h2 className="text-sm font-medium text-white">Import PFX Certificate</h2>

          <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
            <div>
              <label className="block text-xs font-medium text-zinc-200">
                Domain / Wildcard pattern
              </label>
              <input
                type="text"
                value={importDomain}
                onChange={(e) => setImportDomain(e.target.value)}
                placeholder="*.dns.example.com"
                className="mt-1.5 w-full rounded border border-[#363636] bg-[#1e1e1e] px-3 py-1.5 font-mono text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
              />
            </div>

            <div>
              <label className="block text-xs font-medium text-zinc-200">
                Source PFX password (optional)
              </label>
              <input
                type="password"
                value={importPassword}
                onChange={(e) => setImportPassword(e.target.value)}
                placeholder="Leave blank if unprotected"
                className="mt-1.5 w-full rounded border border-[#363636] bg-[#1e1e1e] px-3 py-1.5 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
              />
            </div>
          </div>

          <div>
            <label className="block text-xs font-medium text-zinc-200">
              PFX container (Base64)
            </label>
            <textarea
              rows={4}
              value={importPfx}
              onChange={(e) => setImportPfx(e.target.value)}
              placeholder="Base64-encoded PKCS#12 (.pfx) container..."
              className="mt-1.5 w-full rounded border border-[#363636] bg-[#1e1e1e] p-3 font-mono text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
            />
          </div>

          <label className="flex cursor-pointer items-center gap-2 text-xs text-zinc-300">
            <input
              type="checkbox"
              checked={importSetAsAdmin}
              onChange={(e) => setImportSetAsAdmin(e.target.checked)}
              className="h-4 w-4 accent-[var(--accent)]"
            />
            Set as Admin certificate
          </label>

          <div className="flex flex-wrap items-center gap-3">
            <button
              type="button"
              onClick={() => void handleImportCertificate()}
              disabled={importBusy || !importPfx.trim()}
              className="rounded border border-[#363636] px-3.5 py-1.5 text-xs text-zinc-200 transition hover:border-[var(--accent)] hover:text-white disabled:opacity-50"
            >
              {importBusy ? 'Importing...' : 'Import PFX'}
            </button>

            <label className="cursor-pointer rounded border border-[#363636] px-3 py-1.5 text-xs text-zinc-200 transition hover:border-[var(--accent)] hover:text-white">
              Upload .pfx / .p12
              <input
                type="file"
                accept=".pfx,.p12"
                onChange={(e) => void handlePfxFileUpload(e.target.files?.[0])}
                className="hidden"
              />
            </label>

            {importMessage && (
              <span className={`text-xs ${importMessage.ok ? 'text-zinc-300' : 'text-red-400'}`}>
                {importMessage.text}
              </span>
            )}
          </div>
        </section>
      </div>
    </main>
  );
}
