'use strict';

/**
 * je.js — first load of the New Journal Entry editor (/journal-entry/new).
 * Threshold: loadMs <= 600 (TRALANZ_PHASE1_DESIGN.md §9).
 *
 * Method: authenticated full-page navigation; loadMs = wall time until the
 * line-grid amount inputs exist and the DOM node count has stabilised.
 */

const lib = require('./perf-lib');

lib.runScenario('je', async () => {
  const creds = lib.requireCredentials();
  return lib.withBrowser(async (browser) => {
    const { context, page } = await lib.createPage(browser);
    try {
      await lib.login(page, creds);
      const run = await lib.measurePageLoad(page, `${lib.baseUrl()}/journal-entry/new`, {
        readySelector: '.citus-journal-lines__row input.citus-journal-lines__amount-input',
      });
      return {
        loadMs: run.totalMs,
        interactiveMs: run.totalMs,
        fcpMs: run.fcpMs,
        ttfbMs: run.ttfbMs,
        domInteractiveMs: run.domInteractiveMs,
        domNodes: run.domNodes,
        lineInputs: run.readyCount,
        title: run.title,
      };
    } finally {
      await context.close().catch(() => {});
    }
  });
});
