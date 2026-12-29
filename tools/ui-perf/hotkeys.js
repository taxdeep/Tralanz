'use strict';

/**
 * hotkeys.js — input round-trip latency on the New Journal Entry grid.
 * Threshold: inputRoundTripMs <= 25 (TRALANZ_PHASE1_DESIGN.md §9; P1.3 will
 * extend this scenario to time the hotkey/paste handlers added there).
 *
 * Method (same family as the audit's MutationObserver probe): focus the first
 * JE amount input and type one digit at a time. In the page we record the
 * time from the `keydown` of each keystroke to the moment Blazor Server's
 * round-trip re-render mutates the input's `value` attribute. The first
 * keystroke (focus/init round-trip) is dropped; the median of the rest is the
 * reported metric. No fixed sleeps are used for the measurement itself.
 */

const lib = require('./perf-lib');

function median(values) {
  const sorted = [...values].sort((a, b) => a - b);
  const mid = Math.floor(sorted.length / 2);
  return sorted.length % 2 === 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
}

lib.runScenario('hotkeys', async () => {
  const creds = lib.requireCredentials();
  return lib.withBrowser(async (browser) => {
    const { context, page } = await lib.createPage(browser);
    try {
      await lib.login(page, creds);
      await page.goto(`${lib.baseUrl()}/journal-entry/new`, { waitUntil: 'load' });
      const selector = '.citus-journal-lines__row input.citus-journal-lines__amount-input';
      await page.waitForSelector(selector, { timeout: 20000 });
      await lib.waitDomStable(page);

      await page.locator(selector).first().click();
      // Let the focus round-trip settle so it does not pollute the samples.
      await page.waitForTimeout(300);

      await page.evaluate((sel) => {
        const input = document.querySelector(sel);
        window.__citusRoundTrips = [];
        let lastKeyDown = null;
        input.addEventListener('keydown', () => {
          lastKeyDown = performance.now();
        }, true);
        new MutationObserver(() => {
          if (lastKeyDown !== null) {
            window.__citusRoundTrips.push(performance.now() - lastKeyDown);
            lastKeyDown = null;
          }
        }).observe(input, { attributes: true, attributeFilter: ['value'] });
      }, selector);

      const targetSamples = 8;
      for (let i = 1; i <= targetSamples; i++) {
        await page.keyboard.type(String(i));
        await page
          .waitForFunction((n) => window.__citusRoundTrips.length >= n, i, { timeout: 3000 })
          .catch(() => {});
        await page.waitForTimeout(40);
      }

      const samples = await page.evaluate(() => window.__citusRoundTrips.slice());
      if (samples.length < 2) {
        throw new Error(
          `captured ${samples.length} round-trip sample(s); the value-attribute mutation was not observed (page layout or renderer changed?)`
        );
      }

      const usable = samples.slice(1); // drop the focus/init sample
      const rounded = usable.map((v) => Math.round(v * 10) / 10);

      // P1.3 quick-entry smoke: Alt+N appends exactly one row through the
      // registered hotkey handler (page-level or global JS).
      const beforeRows = await page.locator('.citus-journal-lines__row').count();
      await page.keyboard.press('Alt+n');
      await page.waitForFunction(
        (n) => document.querySelectorAll('.citus-journal-lines__row').length > n,
        beforeRows,
        { timeout: 5000 }
      );
      const afterRows = await page.locator('.citus-journal-lines__row').count();

      return {
        inputRoundTripMs: Math.round(median(usable) * 100) / 100,
        sampleCount: usable.length,
        samplesMs: rounded,
        altNAddedOneRow: afterRows === beforeRows + 1,
      };
    } finally {
      await context.close().catch(() => {});
    }
  });
});
