/*!
 * Mendako <-> @ghostery/adblocker bridge.
 * Load order on proxied page:
 *   1. <script src="/__mendako/js/mendako-net-guard.js" defer></script>
 *   2. <script src="/__mendako/js/ghostery-adblocker.js" defer></script>
 *   3. <script src="/__mendako/js/ghostery-bridge.js" defer></script>
 */
(() => {
  'use strict';

  const ga = window.GhosteryAdblocker;
  const net = window.__mendakoNet;
  if (!ga || !ga.FiltersEngine || !ga.Request) {
    console.warn('[mendako] GhosteryAdblocker bundle is not loaded yet.');
    return;
  }

  // Edit your EasyList / ABP filter rules below:
  const RULES = [
    '||doubleclick.net^',
    '||googlesyndication.com^',
    '||google-analytics.com^',
    '||googletagmanager.com^',
    '||adservice.google.com^',
  ].join('\n');

  const engine = ga.FiltersEngine.parse(RULES);

  if (net && typeof net.setGhosteryFilter === 'function') {
    net.setGhosteryFilter((url, type, sourceUrl) => {
      const req = ga.Request.fromRawDetails({
        url,
        type: type === 'xhr' ? 'xmlhttprequest' : type,
        sourceUrl,
      });
      return engine.match(req).match === true;
    });
    console.info('[mendako] Ghostery adblocker attached to __mendakoNet.');
  } else {
    console.warn('[mendako] window.__mendakoNet is not loaded yet.');
  }
})();
