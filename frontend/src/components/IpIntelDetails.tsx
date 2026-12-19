import { useEffect, useState } from 'react';
import { Globe, Server, ShieldAlert } from 'lucide-react';
import { api, type IpLookupInfoDto } from '../api/client';

const lookupCache = new Map<string, Promise<IpLookupInfoDto>>();

function fetchIpLookupCached(ip: string): Promise<IpLookupInfoDto> {
  const cached = lookupCache.get(ip);
  if (cached) return cached;

  const promise = api.lookupIp(ip).catch((err) => {
    lookupCache.delete(ip);
    throw err;
  });
  lookupCache.set(ip, promise);
  return promise;
}

interface IpIntelDetailsProps {
  ip: string;
}

export function IpIntelDetails({ ip }: IpIntelDetailsProps) {
  const [data, setData] = useState<IpLookupInfoDto | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let active = true;
    setLoading(true);
    setError(null);
    fetchIpLookupCached(ip)
      .then((res) => {
        if (!active) return;
        setData(res);
        setLoading(false);
      })
      .catch((err) => {
        if (!active) return;
        setError(err instanceof Error ? err.message : 'Lookup failed');
        setLoading(false);
      });

    return () => {
      active = false;
    };
  }, [ip]);

  if (loading) {
    return (
      <div className="mt-1.5 text-[10px] text-zinc-500">
        Loading IP details for {ip}...
      </div>
    );
  }

  if (error || !data) {
    return error ? (
      <div className="mt-1.5 text-[10px] text-amber-400/90">
        IP lookup: {error}
      </div>
    ) : null;
  }

  if (data.isPrivateOrLoopback) {
    return (
      <div className="mt-1.5 flex flex-wrap items-center gap-1.5 text-[10px] text-zinc-400">
        <span className="rounded border border-[#333] bg-[#1a1a1a] px-1.5 py-0.5 text-zinc-300">
          Private / Loopback
        </span>
      </div>
    );
  }

  if (data.error) {
    return (
      <div className="mt-1.5 text-[10px] text-amber-400/90">
        ipapi.is: {data.error}
      </div>
    );
  }

  const locationParts = [
    data.location?.countryCode || data.location?.country,
    data.location?.city,
    data.location?.state && data.location.state !== data.location.city ? data.location.state : null,
  ].filter(Boolean);

  const orgName = data.asn?.org || data.company?.name || data.datacenter?.name;
  const flags: { label: string; warn?: boolean }[] = [];
  if (data.isAnycast) flags.push({ label: 'Anycast' });
  if (data.isDatacenter) flags.push({ label: data.datacenter?.name ? `DC: ${data.datacenter.name}` : 'Datacenter' });
  if (data.isVpn) flags.push({ label: 'VPN', warn: true });
  if (data.isProxy) flags.push({ label: 'Proxy', warn: true });
  if (data.isTor) flags.push({ label: 'Tor', warn: true });
  if (data.isAbuser) {
    flags.push({
      label: data.source.includes('spamhaus') ? 'Spamhaus DROP' : 'Abuser',
      warn: true,
    });
  }
  if (data.isCrawler) flags.push({ label: 'Crawler' });
  if (data.isMobile) flags.push({ label: 'Mobile' });
  if (data.isSatellite) flags.push({ label: 'Satellite' });
  if (data.isBogon) flags.push({ label: 'Bogon', warn: true });

  return (
    <div className="mt-1.5 space-y-1 border-t border-[#262626] pt-1.5 text-[10px] text-zinc-400">
      {locationParts.length > 0 && (
        <div className="flex items-center gap-1.5 text-zinc-300">
          <Globe className="h-3 w-3 shrink-0 text-[var(--accent)]" />
          <span className="truncate">
            {locationParts.join(' · ')}
            {data.location?.timezone ? ` (${data.location.timezone})` : ''}
          </span>
        </div>
      )}

      {(data.asn?.asn || orgName) && (
        <div className="flex items-center gap-1.5 text-zinc-300">
          <Server className="h-3 w-3 shrink-0 text-sky-400" />
          <span className="truncate">
            {data.asn?.asn ? `AS${data.asn.asn}` : ''}
            {data.asn?.asn && orgName ? ' · ' : ''}
            {orgName ?? ''}
            {data.asn?.route ? ` (${data.asn.route})` : ''}
            {data.asn?.type ? ` · ${data.asn.type}` : ''}
          </span>
        </div>
      )}

      {data.hostname && (
        <div className="truncate text-zinc-500">
          Host: <span className="text-zinc-300">{data.hostname}</span>
        </div>
      )}

      {flags.length > 0 && (
        <div className="flex flex-wrap items-center gap-1 pt-0.5">
          {flags.map((f) => (
            <span
              key={f.label}
              className={`inline-flex items-center gap-0.5 rounded border px-1.5 py-0.5 text-[9px] font-medium ${
                f.warn
                  ? 'border-amber-500/40 bg-amber-500/10 text-amber-300'
                  : 'border-[#333] bg-[#1a1a1a] text-zinc-300'
              }`}
            >
              {f.warn && <ShieldAlert className="h-2.5 w-2.5" />}
              {f.label}
            </span>
          ))}
        </div>
      )}
      {data.source && (
        <div className="pt-0.5 text-[9px] text-zinc-500">
          Source: <span className="font-mono text-zinc-400">{data.source}</span>
        </div>
      )}
    </div>
  );
}
