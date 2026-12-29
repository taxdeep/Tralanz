'use strict';

/**
 * coa.js — first load of Chart of Accounts (/chart-of-accounts).
 * Threshold: loadMs <= 600 (TRALANZ_PHASE1_DESIGN.md §9).
 *
 * Method: authenticated full-page navigation; loadMs = wall time from goto
 * start until the account table rows are present and the DOM node count has
 * stabilised (4 samples @ 75ms). Also records DOM density and row count so
 * regressions can be attributed (rows / node count) rather than guessed.
 */

const lib = require('./perf-lib');

lib.runScenario('coa', async () => {
  const creds = lib.requireCredentials();
  return lib.withBrowser(async (browser) => {
    const { context, page } = await lib.createPage(browser);
    try {
      await lib.login(page, creds);
      const run = await lib.measurePageLoad(page, `${lib.baseUrl()}/chart-of-accounts`, {
        readySelector: 'table.citus-data-table tbody tr',
      });
      return {
        loadMs: run.totalMs,
        interactiveMs: run.totalMs,
        fcpMs: run.fcpMs,
        ttfbMs: run.ttfbMs,
        domInteractiveMs: run.domInteractiveMs,
        domNodes: run.domNodes,
        tableRows: run.readyCount,
        title: run.title,
      };
    } finally {
      await context.close().catch(() => {});
    }
  });
});
