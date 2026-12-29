'use strict';

/**
 * login.js — cold/warm FCP of the sign-in page. No credentials required.
 * Thresholds: fcpColdMs <= 300, fcpWarmMs <= 200 (TRALANZ_PHASE1_DESIGN.md §9;
 * Phase 0 baseline was 248 / 152 — frozen, must not regress).
 *
 * Method: same as the Phase 0 L4 script — two fresh browser contexts in one
 * browser session; run 0 = cold (new browser, cold server caches), run 1 =
 * warm (server/GC warm, fresh context). FCP comes from the
 * `first-contentful-paint` performance entry, never a fixed sleep.
 */

const lib = require('./perf-lib');

lib.runScenario('login', async () => {
  return lib.withBrowser(async (browser) => {
    const measureOnce = async () => {
      const context = await browser.newContext({ viewport: { width: 1440, height: 900 } });
      const page = await context.newPage();
      const t0 = Date.now();
      await page.goto(`${lib.baseUrl()}/`, { waitUntil: 'load' });
      await page.waitForLoadState('networkidle', { timeout: 15000 }).catch(() => {});
      const wallMs = Date.now() - t0;
      const m = await lib.collectTimings(page);
      await context.close();
      return { wallMs, ...m };
    };

    const cold = await measureOnce();
    const warm = await measureOnce();

    return {
      fcpColdMs: cold.fcpMs,
      fcpWarmMs: warm.fcpMs,
      ttfbColdMs: cold.ttfbMs,
      ttfbWarmMs: warm.ttfbMs,
      wallColdMs: cold.wallMs,
      wallWarmMs: warm.wallMs,
      domInteractiveMs: cold.domInteractiveMs,
      domNodes: cold.domNodes,
      title: cold.title,
    };
  });
});
