import type { GmXhrDetails, GmXhrHandle, GmXhrResponse } from './types';

const PROXY_ENDPOINT = '/__mendako/gm-xhr';

interface ProxyXhrPayload {
  url: string;
  method: string;
  headers: Record<string, string>;
  data?: string;
  timeout_ms?: number;
}

interface ProxyXhrReply {
  status: number;
  status_text: string;
  final_url: string;
  headers: Record<string, string>;
  body: string;
  error?: string;
}

function isSameOrigin(targetUrl: string): boolean {
  try {
    const parsed = new URL(targetUrl, window.location.href);
    return parsed.origin === window.location.origin;
  } catch {
    return true;
  }
}

function formatHeaders(headers: Headers | Record<string, string>): string {
  const lines: string[] = [];
  if (headers instanceof Headers) {
    headers.forEach((v, k) => lines.push(`${k}: ${v}`));
  } else {
    for (const [k, v] of Object.entries(headers)) {
      lines.push(`${k}: ${v}`);
    }
  }
  return lines.join('\r\n');
}

function buildResponse<T>(
  details: GmXhrDetails<T>,
  status: number,
  statusText: string,
  responseHeaders: string,
  responseText: string,
  finalUrl: string,
): GmXhrResponse<T> {
  let response: unknown = responseText;
  if (details.responseType === 'json') {
    try {
      response = JSON.parse(responseText);
    } catch {
      response = null;
    }
  } else if (details.responseType === 'blob') {
    response = new Blob([responseText]);
  } else if (details.responseType === 'arraybuffer') {
    response = new TextEncoder().encode(responseText).buffer;
  }
  return {
    readyState: 4,
    status,
    statusText,
    responseHeaders,
    responseText,
    response: response as T,
    finalUrl,
  };
}

export function gmXmlHttpRequest<T = string>(details: GmXhrDetails<T>): GmXhrHandle {
  const controller = new AbortController();
  let aborted = false;
  const method = (details.method || 'GET').toUpperCase();
  const absUrl = new URL(details.url, window.location.href).href;

  const timer = details.timeout && details.timeout > 0
    ? window.setTimeout(() => {
        if (aborted) return;
        aborted = true;
        controller.abort();
        details.ontimeout?.();
      }, details.timeout)
    : null;

  const cleanup = () => {
    if (timer !== null) window.clearTimeout(timer);
  };

  const run = async () => {
    try {
      if (isSameOrigin(absUrl)) {
        const res = await fetch(absUrl, {
          method,
          headers: details.headers,
          body: details.data as BodyInit | undefined,
          credentials: details.anonymous ? 'omit' : (details.withCredentials ? 'include' : 'same-origin'),
          signal: controller.signal,
        });
        const text = await res.text();
        cleanup();
        const gmRes = buildResponse(
          details,
          res.status,
          res.statusText,
          formatHeaders(res.headers),
          text,
          res.url || absUrl,
        );
        details.onreadystatechange?.(gmRes);
        details.onload?.(gmRes);
        return;
      }

      // Cross-origin request routed through Mendako MITM SSRF-protected proxy endpoint
      const payload: ProxyXhrPayload = {
        url: absUrl,
        method,
        headers: details.headers || {},
        data: typeof details.data === 'string' ? details.data : undefined,
        timeout_ms: details.timeout,
      };
      const proxyRes = await fetch(PROXY_ENDPOINT, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
        signal: controller.signal,
      });
      const json = (await proxyRes.json()) as ProxyXhrReply;
      cleanup();
      if (!proxyRes.ok || json.error) {
        const errRes = buildResponse(
          details,
          json.status || proxyRes.status,
          json.status_text || json.error || proxyRes.statusText,
          formatHeaders(json.headers || {}),
          json.body || json.error || '',
          json.final_url || absUrl,
        );
        details.onerror?.(errRes);
        return;
      }
      const gmRes = buildResponse(
        details,
        json.status,
        json.status_text,
        formatHeaders(json.headers || {}),
        json.body,
        json.final_url || absUrl,
      );
      details.onreadystatechange?.(gmRes);
      details.onload?.(gmRes);
    } catch (err) {
      cleanup();
      if (aborted) return;
      const errRes = buildResponse(
        details,
        0,
        err instanceof Error ? err.message : 'Network error',
        '',
        '',
        absUrl,
      );
      details.onerror?.(errRes);
    }
  };

  void run();

  return {
    abort() {
      if (aborted) return;
      aborted = true;
      cleanup();
      controller.abort();
      details.onabort?.();
    },
  };
}
