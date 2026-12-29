/*!
 * Mendako Net Guard — default MITM network proxy & filtering script.
 * Wraps fetch, XMLHttpRequest, sendBeacon, and WebSocket with Proxy/native-masked
 * hooks, masks Function.prototype.toString as [native code], and propagates into
 * same-origin iframes automatically.
 *
 * Public API: window.__mendakoNet
 *   - block(pattern: string | RegExp)
 *   - allow(pattern: string | RegExp)
 *   - addRule(rule: { type?: 'allow' | 'block', match: string | RegExp | ((ctx) => boolean | 'allow' | 'block' | { redirect: string }) })
 *   - onRequest(fn: (ctx) => void)
 *   - setGhosteryFilter(fn: ((url: string, type: string, sourceUrl: string) => boolean) | null)
 *   - listRules()
 *   - clearRules()
 *   - stats()
 */
(() => {
  'use strict';

  const GUARD_KEY = Symbol.for('mendako.net_guard.v1');
  const ROOT = (() => {
    try {
      return window.top && window.top[GUARD_KEY] ? window.top : window;
    } catch {
      return window;
    }
  })();

  // Shared state across same-origin iframes
  const shared = ROOT[GUARD_KEY] || {
    rules: [],
    listeners: [],
    ghosteryFilter: null,
    stats: { total: 0, blocked: 0, allowed: 0, redirected: 0, errors: 0 },
    masked: new WeakMap(),
    patchedWindows: new WeakSet(),
  };

  if (!ROOT[GUARD_KEY]) {
    try {
      Object.defineProperty(ROOT, GUARD_KEY, {
        value: shared,
        configurable: false,
        enumerable: false,
        writable: false,
      });
    } catch {
      // Fallback if frozen
    }
  }

  function matchPattern(pattern, url) {
    if (!pattern) return false;
    if (typeof pattern === 'string') return url.includes(pattern);
    if (pattern instanceof RegExp) return pattern.test(url);
    return false;
  }

  function toAbsUrl(raw, baseHref) {
    try {
      return new URL(String(raw), baseHref).href;
    } catch {
      return String(raw);
    }
  }

  function evaluate(ctx) {
    shared.stats.total += 1;

    for (const cb of shared.listeners) {
      try {
        cb(ctx);
      } catch {
        shared.stats.errors += 1;
      }
    }

    // 1. Explicit user rules (allow overrides block if placed earlier)
    for (const rule of shared.rules) {
      try {
        if (typeof rule.match === 'function') {
          const out = rule.match(ctx);
          if (out === 'allow') {
            shared.stats.allowed += 1;
            return { action: 'allow' };
          }
          if (out === 'block' || out === true) {
            shared.stats.blocked += 1;
            return { action: 'block', reason: rule.name || 'custom-fn' };
          }
          if (out && typeof out === 'object' && typeof out.redirect === 'string') {
            shared.stats.redirected += 1;
            return { action: 'redirect', url: out.redirect };
          }
        } else if (matchPattern(rule.match, ctx.url)) {
          if (rule.type === 'allow') {
            shared.stats.allowed += 1;
            return { action: 'allow' };
          }
          shared.stats.blocked += 1;
          return { action: 'block', reason: rule.name || String(rule.match) };
        }
      } catch {
        shared.stats.errors += 1;
      }
    }

    // 2. Optional @ghostery/adblocker filter hook
    if (typeof shared.ghosteryFilter === 'function') {
      try {
        if (shared.ghosteryFilter(ctx.url, ctx.type, ctx.sourceUrl)) {
          shared.stats.blocked += 1;
          return { action: 'block', reason: 'ghostery' };
        }
      } catch {
        shared.stats.errors += 1;
      }
    }

    shared.stats.allowed += 1;
    return { action: 'allow' };
  }

  function maskAsNative(fn, name) {
    if (typeof fn !== 'function') return fn;
    const label = name || fn.name || '';
    shared.masked.set(fn, `function ${label}() { [native code] }`);
    return fn;
  }

  function patchWindow(win) {
    if (!win || shared.patchedWindows.has(win)) return;
    let doc;
    try {
      doc = win.document;
      // Touch a property to verify same-origin access
      void win.location.href;
    } catch {
      return;
    }
    shared.patchedWindows.add(win);

    // 1. Mask Function.prototype.toString so wrapped functions look native
    const origToString = win.Function.prototype.toString;
    if (typeof origToString === 'function') {
      const wrappedToString = new Proxy(origToString, {
        apply(target, thisArg, args) {
          if (shared.masked.has(thisArg)) {
            return shared.masked.get(thisArg);
          }
          return Reflect.apply(target, thisArg, args);
        },
      });
      maskAsNative(wrappedToString, 'toString');
      try {
        Object.defineProperty(win.Function.prototype, 'toString', {
          value: wrappedToString,
          configurable: true,
          writable: true,
          enumerable: false,
        });
      } catch {
        // Ignore if non-configurable
      }
    }

    // 2. Wrap fetch with Proxy
    if (typeof win.fetch === 'function') {
      const origFetch = win.fetch;
      const proxiedFetch = new Proxy(origFetch, {
        apply(target, thisArg, args) {
          const input = args[0];
          const init = args[1] || {};
          const rawUrl = typeof input === 'string'
            ? input
            : (input && typeof input.url === 'string' ? input.url : String(input));
          const method = String(
            init.method || (input && input.method) || 'GET',
          ).toUpperCase();
          const url = toAbsUrl(rawUrl, win.location.href);
          const decision = evaluate({
            url,
            method,
            type: 'fetch',
            sourceUrl: win.location.href,
            init,
          });
          if (decision.action === 'block') {
            return win.Promise.reject(new win.TypeError('Blocked by Mendako Net Guard'));
          }
          if (decision.action === 'redirect' && decision.url) {
            const nextArgs = args.slice();
            nextArgs[0] = typeof input === 'string' ? decision.url : new win.Request(decision.url, input);
            return Reflect.apply(target, thisArg, nextArgs);
          }
          return Reflect.apply(target, thisArg, args);
        },
      });
      maskAsNative(proxiedFetch, 'fetch');
      win.fetch = proxiedFetch;
    }

    // 3. Wrap XMLHttpRequest.prototype.open & send
    const xhrProto = win.XMLHttpRequest && win.XMLHttpRequest.prototype;
    if (xhrProto && typeof xhrProto.open === 'function' && typeof xhrProto.send === 'function') {
      const xhrMeta = new WeakMap();
      const origOpen = xhrProto.open;
      const origSend = xhrProto.send;

      const wrappedOpen = new Proxy(origOpen, {
        apply(target, thisArg, args) {
          const method = String(args[0] || 'GET').toUpperCase();
          const url = toAbsUrl(args[1] || '', win.location.href);
          const decision = evaluate({
            url,
            method,
            type: 'xhr',
            sourceUrl: win.location.href,
          });
          xhrMeta.set(thisArg, decision);
          if (decision.action === 'redirect' && decision.url) {
            const nextArgs = args.slice();
            nextArgs[1] = decision.url;
            return Reflect.apply(target, thisArg, nextArgs);
          }
          return Reflect.apply(target, thisArg, args);
        },
      });

      const wrappedSend = new Proxy(origSend, {
        apply(target, thisArg, args) {
          const decision = xhrMeta.get(thisArg);
          if (decision && decision.action === 'block') {
            try {
              thisArg.abort();
            } catch {
              // Ignore
            }
            return undefined;
          }
          return Reflect.apply(target, thisArg, args);
        },
      });

      maskAsNative(wrappedOpen, 'open');
      maskAsNative(wrappedSend, 'send');
      xhrProto.open = wrappedOpen;
      xhrProto.send = wrappedSend;
    }

    // 4. Wrap navigator.sendBeacon
    if (win.navigator && typeof win.navigator.sendBeacon === 'function') {
      const origBeacon = win.navigator.sendBeacon;
      const wrappedBeacon = new Proxy(origBeacon, {
        apply(target, thisArg, args) {
          const url = toAbsUrl(args[0] || '', win.location.href);
          const decision = evaluate({
            url,
            method: 'POST',
            type: 'beacon',
            sourceUrl: win.location.href,
          });
          if (decision.action === 'block') {
            return true; // Pretend queued so page telemetry does not crash
          }
          return Reflect.apply(target, thisArg, args);
        },
      });
      maskAsNative(wrappedBeacon, 'sendBeacon');
      try {
        win.navigator.sendBeacon = wrappedBeacon;
      } catch {
        // Read-only in some contexts
      }
    }

    // 5. Wrap WebSocket constructor
    if (typeof win.WebSocket === 'function') {
      const OrigWS = win.WebSocket;
      const ProxiedWS = new Proxy(OrigWS, {
        construct(target, args, newTarget) {
          const url = toAbsUrl(args[0] || '', win.location.href);
          const decision = evaluate({
            url,
            method: 'WS',
            type: 'websocket',
            sourceUrl: win.location.href,
          });
          if (decision.action === 'block') {
            throw new win.DOMException('Blocked by Mendako Net Guard', 'SecurityError');
          }
          if (decision.action === 'redirect' && decision.url) {
            const nextArgs = args.slice();
            nextArgs[0] = decision.url;
            return Reflect.construct(target, nextArgs, newTarget);
          }
          return Reflect.construct(target, args, newTarget);
        },
      });
      maskAsNative(ProxiedWS, 'WebSocket');
      win.WebSocket = ProxiedWS;
    }

    // 6. Patch iframe contentWindow / contentDocument getters
    const iframeProto = win.HTMLIFrameElement && win.HTMLIFrameElement.prototype;
    if (iframeProto) {
      for (const prop of ['contentWindow', 'contentDocument']) {
        const desc = Object.getOwnPropertyDescriptor(iframeProto, prop);
        if (!desc || typeof desc.get !== 'function') continue;
        const origGet = desc.get;
        const wrappedGet = new Proxy(origGet, {
          apply(target, thisArg, args) {
            const result = Reflect.apply(target, thisArg, args);
            try {
              if (prop === 'contentWindow' && result) {
                patchWindow(result);
              } else if (prop === 'contentDocument' && result && result.defaultView) {
                patchWindow(result.defaultView);
              }
            } catch {
              // Cross-origin iframe
            }
            return result;
          },
        });
        maskAsNative(wrappedGet, `get ${prop}`);
        try {
          Object.defineProperty(iframeProto, prop, {
            ...desc,
            get: wrappedGet,
          });
        } catch {
          // Ignore non-configurable
        }
      }
    }

    // 7. Patch existing and dynamically inserted iframes
    const patchAllIframes = () => {
      if (!doc || !doc.querySelectorAll) return;
      const frames = doc.querySelectorAll('iframe');
      for (const frame of frames) {
        try {
          if (frame.contentWindow) patchWindow(frame.contentWindow);
        } catch {
          // Cross-origin iframe
        }
      }
    };

    patchAllIframes();
    if (typeof win.MutationObserver === 'function' && doc) {
      const observer = new win.MutationObserver((mutations) => {
        for (const m of mutations) {
          for (const node of m.addedNodes) {
            if (!node || node.nodeType !== 1) continue;
            if (node.tagName === 'IFRAME') {
              try {
                if (node.contentWindow) patchWindow(node.contentWindow);
              } catch {
                // Cross-origin
              }
              node.addEventListener('load', () => {
                try {
                  if (node.contentWindow) patchWindow(node.contentWindow);
                } catch {
                  // Cross-origin
                }
              });
            } else if (node.querySelectorAll) {
              const nested = node.querySelectorAll('iframe');
              for (const f of nested) {
                try {
                  if (f.contentWindow) patchWindow(f.contentWindow);
                } catch {
                  // Cross-origin
                }
              }
            }
          }
        }
      });
      observer.observe(doc.documentElement || doc, { childList: true, subtree: true });
    }

    // Expose public filtering API on every patched window
    const api = {
      addRule(rule) {
        if (!rule) return;
        shared.rules.push(rule);
      },
      block(match, name) {
        shared.rules.push({ type: 'block', match, name: name || String(match) });
      },
      allow(match, name) {
        shared.rules.unshift({ type: 'allow', match, name: name || String(match) });
      },
      onRequest(fn) {
        if (typeof fn === 'function') shared.listeners.push(fn);
      },
      setGhosteryFilter(fn) {
        shared.ghosteryFilter = typeof fn === 'function' ? fn : null;
      },
      listRules() {
        return shared.rules.slice();
      },
      clearRules() {
        shared.rules.length = 0;
      },
      stats() {
        return { ...shared.stats };
      },
    };

    try {
      Object.defineProperty(win, '__mendakoNet', {
        value: api,
        configurable: true,
        enumerable: false,
        writable: false,
      });
    } catch {
      win.__mendakoNet = api;
    }
  }

  patchWindow(window);
})();
