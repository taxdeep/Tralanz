'use strict';

/**
 * paybills.js — in-app route switch to Pay Bills (/pay-bills).
 * Threshold: switchMs <= 500 (TRALANZ_PHASE1_DESIGN.md §9).
 *
 * Method: land on /dashboard, then click the real sidebar link to pay-bills
 * (Blazor Server routing, no full page reload); switchMs = wall time from the
 * click until the pathname is /pay-bills and the DOM node count has
 * stabilised.
 *
 * Ready marker: `.tz-doc-totals-panel` is rendered unconditionally by the Pay
 * Bills canvas. The previous marker `table.citus-data-table` only exists after
 * a vendor with open bills is chosen, so on a fresh page it never appears and
 * the 20s waitForSelector fallback would dominate the measurement (see
 * README "Notes / limits", 2026-12-31 isolated re-run).
 */

const lib = require('./perf-lib');

lib.runScenario('paybills', async () => {
  const creds = lib.requireCredentials();
  return lib.withBrowser(async (browser) => {
    const { context, page } = await lib.createPage(browser);
    try {
      await lib.login(page, creds);
      const landing = await lib.measurePageLoad(page, `${lib.baseUrl()}/dashboard`, {
        readySelector: '.citus-page-header',
      });
      const run = await lib.measureRouteSwitch(page, {
        linkSelector: 'a.citus-nav-menu__link[href="pay-bills"]',
        expandCollapsedSections: true,
        expectPath: '/pay-bills',
        readySelector: '.tz-doc-totals-panel',
      });
      return {
        switchMs: run.totalMs,
        interactiveMs: run.totalMs,
        landingMs: landing.totalMs,
        fcpMs: run.fcpMs,
        ttfbMs: run.ttfbMs,
        domInteractiveMs: run.domInteractiveMs,
        domNodes: run.domNodes,
        readyMarkers: run.readyCount,
        title: run.title,
      };
    } finally {
      await context.close().catch(() => {});
    }
  });
});
