const IPV4_EXACT_RE = /^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}$/;

// Matches IPv4 or IPv6 tokens (including bracketed [ipv6]:port and IPv4-mapped ::ffff:a.b.c.d); avoids matching HH:MM:SS timestamps by requiring :: or 5+ colons for IPv6.
const INLINE_IP_RE = /(\[[0-9a-fA-F:.%]+\](?::\d{1,5})?|(?:::(?:[fF]{4}:)?)?\b(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}\b|(?:[0-9a-fA-F]{0,4}:){2,7}[0-9a-fA-F]{0,4}(?:%[0-9a-zA-Z_-]+)?)/g;

const IPV4_MAPPED_DOTTED_RE = /^(?:::(?:ffff:)?|0{1,4}(?::0{1,4}){4}:ffff:)(\d{1,3}(?:\.\d{1,3}){3})$/i;
const IPV4_MAPPED_HEX_RE = /^(?:::ffff:|0{1,4}(?::0{1,4}){4}:ffff:)([0-9a-f]{1,4}):([0-9a-f]{1,4})$/i;

export function normalizeIpv4Mapped(value: string): string {
  const dotted = IPV4_MAPPED_DOTTED_RE.exec(value);
  if (dotted && isValidIpv4(dotted[1])) {
    return dotted[1];
  }

  const hex = IPV4_MAPPED_HEX_RE.exec(value);
  if (hex) {
    const hi = Number.parseInt(hex[1], 16);
    const lo = Number.parseInt(hex[2], 16);
    return `${(hi >> 8) & 0xff}.${hi & 0xff}.${(lo >> 8) & 0xff}.${lo & 0xff}`;
  }

  return value;
}

export function isPrivateOrLoopbackIp(ip: string): boolean {
  const normalized = normalizeIpv4Mapped(ip.trim().toLowerCase());
  if (isValidIpv4(normalized)) {
    const [a, b] = normalized.split('.').map(Number);
    return (
      a === 10 ||
      a === 127 ||
      a === 0 ||
      (a === 169 && b === 254) ||
      (a === 172 && b >= 16 && b <= 31) ||
      (a === 192 && b === 168) ||
      (a === 100 && b >= 64 && b <= 127)
    );
  }
  return (
    normalized === '::1' ||
    normalized === '::' ||
    normalized.startsWith('fc') ||
    normalized.startsWith('fd') ||
    normalized.startsWith('fe80:')
  );
}

export function formatEndpointDisplay(raw: string): string {
  const trimmed = raw.trim();
  if (!trimmed) return raw;

  if (trimmed.startsWith('[')) {
    const closeIdx = trimmed.indexOf(']');
    if (closeIdx > 1) {
      const inside = trimmed.slice(1, closeIdx);
      const rest = trimmed.slice(closeIdx + 1);
      const normalized = normalizeIpv4Mapped(inside);
      if (normalized !== inside && isValidIpv4(normalized)) {
        return `${normalized}${rest}`;
      }
    }
  }

  return normalizeIpv4Mapped(trimmed);
}

export function isValidIpv4(value: string): boolean {
  return IPV4_EXACT_RE.test(value);
}

export function isValidIpv6(value: string): boolean {
  if (!value.includes(':') || !/^[0-9a-fA-F:]+$/.test(value)) {
    return false;
  }

  const colonCount = (value.match(/:/g) ?? []).length;
  // Compressed IPv6 has '::'; uncompressed IPv6 has 7 colons. Prevents matching HH:MM:SS (2 colons).
  if (!value.includes('::') && colonCount < 7) {
    return false;
  }

  const doubleColonParts = value.split('::');
  if (doubleColonParts.length > 2) {
    return false;
  }

  const groups = value.split(':').filter((g) => g.length > 0);
  if (groups.some((g) => g.length > 4)) {
    return false;
  }

  return doubleColonParts.length === 2 ? groups.length <= 7 : groups.length === 8;
}

export function extractCleanIp(raw: string): string | null {
  let candidate = raw.trim();
  if (!candidate) return null;

  // Strip common DNS answer record prefixes like "A 1.2.3.4" or "AAAA 2606:4700::1"
  candidate = candidate.replace(/^(?:A|AAAA)\s+/i, '').trim();

  // Handle [ipv6]:port or [ipv6]
  if (candidate.startsWith('[')) {
    const closeIdx = candidate.indexOf(']');
    if (closeIdx > 1) {
      candidate = candidate.slice(1, closeIdx);
    }
  } else {
    // Handle ipv4:port (single colon)
    const firstColon = candidate.indexOf(':');
    if (firstColon > 0 && candidate.indexOf(':', firstColon + 1) === -1) {
      const maybePort = candidate.slice(firstColon + 1);
      if (/^\d{1,5}$/.test(maybePort)) {
        candidate = candidate.slice(0, firstColon);
      }
    }
  }

  // Strip optional IPv6 zone ID (e.g., fe80::1%eth0)
  const zoneIdx = candidate.indexOf('%');
  if (zoneIdx >= 0) {
    candidate = candidate.slice(0, zoneIdx);
  }

  // Unwrap IPv4-mapped IPv6 (e.g. ::ffff:35.210.240.68 -> 35.210.240.68)
  candidate = normalizeIpv4Mapped(candidate);

  if (isValidIpv4(candidate) || isValidIpv6(candidate)) {
    return candidate;
  }

  return null;
}

export function buildIpLookupUrl(ip: string): string {
  return `https://platform.censys.io/hosts/${encodeURIComponent(ip)}`;
}

export interface TextIpSegment {
  text: string;
  ip: string | null;
}

export function splitTextWithIps(text: string): TextIpSegment[] {
  const segments: TextIpSegment[] = [];
  let lastIndex = 0;

  INLINE_IP_RE.lastIndex = 0;
  let match: RegExpExecArray | null;
  while ((match = INLINE_IP_RE.exec(text)) !== null) {
    const token = match[0];
    const start = match.index;
    const prevChar = start > 0 ? text[start - 1] : '';
    const nextChar = start + token.length < text.length ? text[start + token.length] : '';

    // Avoid matching substrings of version numbers like 1.2.3.4.5 or domain labels
    const clean =
      prevChar === '.' || nextChar === '.' ? null : extractCleanIp(token);

    if (!clean) {
      continue;
    }

    if (start > lastIndex) {
      segments.push({ text: text.slice(lastIndex, start), ip: null });
    }
    segments.push({ text: token, ip: clean });
    lastIndex = start + token.length;
  }

  if (lastIndex < text.length) {
    segments.push({ text: text.slice(lastIndex), ip: null });
  }

  return segments.length > 0 ? segments : [{ text, ip: null }];
}
