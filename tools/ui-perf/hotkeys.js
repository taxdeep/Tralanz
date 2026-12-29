'use strict';

/**
 * hotkeys.js — P1.3 quick-entry end-to-end rehearsal on the New Journal Entry
 * page: input round-trip latency, keyboard shortcuts, browser draft cycle, and
 * TSV clipboard paste (valid rows + problem rows).
 *
 * Budget: inputRoundTripMs <= 25 (TRALANZ_PHASE1_DESIGN.md §9). The remaining
 * numbers and booleans are recorded in perf.json as rehearsal evidence without
 * imposing a latency budget on SignalR round-trips.
 *
 * Env vars (optional, for isolated test environments):
 *   CITUS_PERF_DEBIT_ACCOUNT    exact account code for the valid debit line
 *   CITUS_PERF_CREDIT_ACCOUNT   exact account code for the valid credit line
 *   CITUS_PERF_POST_ON_ENTER    '1' to also rehearse Ctrl+Enter posting
 *
 * Method: real keyboard events + a synthetic ClipboardEvent('paste') carrying
 * text/plain TSV, dispatched to the grid's paste container. No clipboard
 * permission is required and no fixed sleeps are used for measurement.
 */

const lib = require('./perf-lib');

const ROW_SEL = '.citus-journal-lines__row';
const PASTE_SEL = '.tz-doc-line-grid__scroll';
const DEBIT_ACCOUNT = process.env.CITUS_PERF_DEBIT_ACCOUNT || '1000';
const CREDIT_ACCOUNT = process.env.CITUS_PERF_CREDIT_ACCOUNT || '2000';
const POST_ON_ENTER = process.env.CITUS_PERF_POST_ON_ENTER === '1';

function median(values) {
  const sorted = [...values].sort((a, b) => a - b);
  const mid = Math.floor(sorted.length / 2);
  return sorted.length % 2 === 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
}

function round1(ms) {
  return Math.round(ms * 10) / 10;
}

async function timed(fn) {
  const t0 = Date.now();
  const value = await fn();
  return { value, ms: Date.now() - t0 };
}

async function noticeText(page) {
  return page.evaluate(() =>
    Array.from(document.querySelectorAll('.citus-alert'))
      .map((el) => el.textContent || '')
      .join(' | ')
  );
}

async function rowCount(page) {
  return page.locator(ROW_SEL).count();
}

async function pasteTsv(page, text, predicate, arg) {
  await page.evaluate(
    ({ text, sel }) => {
      const container = document.querySelector(sel);
      if (!container) throw new Error(`paste container "${sel}" not found`);
      const dt = new DataTransfer();
      dt.setData('text/plain', text);
      const evt = new ClipboardEvent('paste', {
        clipboardData: dt,
        bubbles: true,
        cancelable: true,
      });
      window.__citusPasteStartedAt = performance.now();
      container.dispatchEvent(evt);
    },
    { text, sel: PASTE_SEL }
  );
  try {
    await page.waitForFunction(predicate, arg, { timeout: 12000 });
  } catch (err) {
    const state = await page.evaluate(() => ({
      rows: document.querySelectorAll('.citus-journal-lines__row').length,
      notices: Array.from(document.querySelectorAll('.citus-alert')).map((el) => el.textContent || '').join(' | '),
      debit0: document.querySelector('input[data-je-row="0"][data-je-field="debit"]')?.value,
      credit1: document.querySelector('input[data-je-row="1"][data-je-field="credit"]')?.value,
      bound: document.querySelector('.tz-doc-line-grid__scroll')?.dataset.citusPasteBound,
    }));
    console.log('[diag] paste wait timed out:', JSON.stringify(state));
    throw err;
  }
  return page.evaluate(() => Math.round(performance.now() - window.__citusPasteStartedAt));
}

lib.runScenario('hotkeys', async () => {
  const creds = lib.requireCredentials();
  return lib.withBrowser(async (browser) => {
    const { context, page } = await lib.createPage(browser);
    try {
      await lib.login(page, creds);
      await page.goto(`${lib.baseUrl()}/journal-entry/new`, { waitUntil: 'load' });
      await page.waitForSelector(ROW_SEL, { timeout: 20000 });
      await page.waitForSelector('[data-citus-hotkey="add-line"]', { timeout: 20000 });
      await lib.waitDomStable(page);

      // ------------------------------------------------------------------
      // 1. Existing metric: keydown -> Blazor totals re-render round-trip.
      // ------------------------------------------------------------------
      const amountSel = `${ROW_SEL} input.citus-journal-lines__amount-input`;
      await page.locator(amountSel).first().click();
      await page.waitForTimeout(300); // focus/init round-trip settles

      // Blazor's value-attribute diff does not necessarily rewrite the
      // attribute on @oninput, so observe the totals panel that re-renders
      // after each server round-trip instead.
      await page.evaluate((sel) => {
        const input = document.querySelector(sel);
        const totals = document.querySelector('.tz-doc-totals-panel');
        if (!input || !totals) throw new Error('amount input or totals panel missing');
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
        }).observe(totals, { childList: true, characterData: true, subtree: true });
      }, amountSel);

      const targetSamples = 8;
      for (let i = 1; i <= targetSamples; i++) {
        await page.keyboard.type(String(i));
        await page
          .waitForFunction((n) => window.__citusRoundTrips.length >= n, i, { timeout: 5000 })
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

      // ------------------------------------------------------------------
      // 2. Hotkey rehearsal: Alt+N from a grid cell and from a header field.
      //    Both must add exactly one row (no double handling by global JS).
      // ------------------------------------------------------------------
      const beforeGridAltN = await rowCount(page);
      const gridAltN = await timed(async () => {
        await page.keyboard.press('Alt+n');
        await page.waitForFunction(
          (n) => document.querySelectorAll('.citus-journal-lines__row').length === n + 1,
          beforeGridAltN,
          { timeout: 8000 }
        );
        return rowCount(page);
      });
      await page.waitForTimeout(150); // allow any duplicate round-trip to land
      const afterGridAltN = await rowCount(page);

      const headerSel = 'input.citus-form-field__input[maxlength="32"]';
      await page.locator(headerSel).first().click();
      const beforeGlobalAltN = await rowCount(page);
      const globalAltN = await timed(async () => {
        await page.keyboard.press('Alt+n');
        await page.waitForFunction(
          (n) => document.querySelectorAll('.citus-journal-lines__row').length === n + 1,
          beforeGlobalAltN,
          { timeout: 8000 }
        );
        return rowCount(page);
      });
      await page.waitForTimeout(150);
      const afterGlobalAltN = await rowCount(page);

      // ------------------------------------------------------------------
      // 3. Enter moves to the next row's debit cell; F2 focuses the grid.
      // ------------------------------------------------------------------
      await page.locator(`${ROW_SEL} input[data-je-row="0"][data-je-field="debit"]`).click();
      await page.keyboard.press('Enter');
      await page.waitForFunction(
        () => document.activeElement &&
          document.activeElement.getAttribute('data-je-row') === '1' &&
          document.activeElement.getAttribute('data-je-field') === 'debit',
        null,
        { timeout: 8000 }
      );
      const enterMovedToNextRowDebit = true;

      await page.locator(headerSel).first().click();
      await page.keyboard.press('F2');
      await page.waitForFunction(
        () => document.activeElement &&
          document.activeElement.closest('.citus-journal-lines__row') !== null,
        null,
        { timeout: 5000 }
      );
      const f2FocusedFirstAccount = true;

      // Escape closes the account-picker suggestions opened by F2.
      await page.waitForSelector('.citus-account-picker__option-name', { timeout: 8000 });
      const overlayBeforeEsc = await page.locator('.citus-account-picker__option-name').count();
      await page.keyboard.press('Escape');
      await page.waitForFunction(
        () => document.querySelectorAll('.citus-account-picker__option-name').length === 0,
        null,
        { timeout: 5000 }
      );
      const escClosedOverlay = overlayBeforeEsc > 0;
      // Move focus out of the account picker before clicking toolbar buttons.
      await page.locator(headerSel).first().click();

      // ------------------------------------------------------------------
      // 4. Ctrl+S saves a company-scoped browser draft (not posted);
      //    Restore draft brings the lines back after clearing.
      // ------------------------------------------------------------------
      const rowsBeforeDraft = await rowCount(page);
      const ctrlS = await timed(async () => {
        await page.keyboard.press('Control+s');
        await page.waitForFunction(
          () => Object.keys(localStorage).some((k) => k.startsWith('citus.je-draft.')) &&
            Array.from(document.querySelectorAll('.citus-alert')).some((el) =>
              (el.textContent || '').includes('Draft saved in this browser (not posted)')
            ),
          null,
          { timeout: 8000 }
        );
      });
      const draftSaved = await noticeText(page);
      const draftKey = await page.evaluate(
        () => Object.keys(localStorage).find((k) => k.startsWith('citus.je-draft.')) || null
      );

      // Account-picker suggestions are absolutely positioned above the toolbar;
      // dismiss any that re-opened during the draft round-trip.
      await page.evaluate(() => {
        document.querySelectorAll('.citus-account-picker__input').forEach((el) => el.blur());
      });
      await page.keyboard.press('Escape');
      await page.waitForFunction(
        () => document.querySelectorAll('.citus-account-picker__option-name').length === 0,
        null,
        { timeout: 5000 }
      );
      await page.getByRole('button', { name: /Clear all lines/i }).click();
      await page.waitForFunction(() => document.querySelectorAll('.citus-journal-lines__row').length === 1, null, {
        timeout: 8000,
      });
      await page.getByRole('button', { name: /Restore draft/i }).click();
      await page.waitForFunction((n) => document.querySelectorAll('.citus-journal-lines__row').length === n, rowsBeforeDraft, {
        timeout: 8000,
      });
      const draftRestored = (await rowCount(page)) === rowsBeforeDraft;

      // ------------------------------------------------------------------
      // 5. Valid TSV paste: two balanced lines, no problem rows.
      // ------------------------------------------------------------------
      const validTsv = [
        `${DEBIT_ACCOUNT}\t25.00\t\tPaste debit memo`,
        `${CREDIT_ACCOUNT}\t\t25.00\tPaste credit memo`,
      ].join('\n');
      // ReplaceLines keeps at least four rows, so assert on the notice and the
      // first two populated rows rather than the exact total row count.
      const validNoticePredicate = () =>
        Array.from(document.querySelectorAll('.citus-alert')).some((el) =>
          (el.textContent || '').includes('Pasted 2 row(s)')
        ) &&
        parseFloat(document.querySelector('input[data-je-row="1"][data-je-field="credit"]')?.value || '') === 25;
      const pasteValidMs = await pasteTsv(page, validTsv, validNoticePredicate, null);
      const validNotice = await noticeText(page);
      const validProblemRows = await page.locator(`${ROW_SEL}--problem`).count();
      const validValues = await page.evaluate(() => ({
        debitRow0: document.querySelector('input[data-je-row="0"][data-je-field="debit"]')?.value || '',
        creditRow1: document.querySelector('input[data-je-row="1"][data-je-field="credit"]')?.value || '',
        memoRow0: document.querySelector('input[data-je-row="0"][data-je-field="description"]')?.value || '',
      }));
      const pasteValidNoProblem = validProblemRows === 0 && validNotice.includes('Pasted 2 row(s)');
      const pasteValidBalanced =
        Math.abs(parseFloat(validValues.debitRow0) - 25) < 0.001 &&
        Math.abs(parseFloat(validValues.creditRow1) - 25) < 0.001 &&
        validValues.memoRow0 === 'Paste debit memo';

      // ------------------------------------------------------------------
      // 6. Problem-row TSV paste: unmatched account + invalid amount are
      //    kept in place, highlighted, and never auto-balanced.
      // ------------------------------------------------------------------
      const problemTsv = [
        `${DEBIT_ACCOUNT}\t10.00\t\tValid row`,
        `NO-SUCH-ACCOUNT\t10.00\t\tUnmatched account`,
        `${CREDIT_ACCOUNT}\t\tnot-a-number\t\tBad amount`,
      ].join('\n');
      const problemNoticePredicate = () =>
        document.querySelectorAll('.citus-journal-lines__row--problem').length === 2 &&
        Array.from(document.querySelectorAll('.citus-alert')).some((el) =>
          (el.textContent || '').includes('need attention')
        );
      const pasteProblemMs = await pasteTsv(page, problemTsv, problemNoticePredicate, null);
      const problemNotice = await noticeText(page);
      const problemValues = await page.evaluate(() => ({
        unmatchedAccount:
          document.querySelector('.citus-journal-lines__row[data-je-row="1"] .citus-account-picker__input')?.value || '',
        rawCreditRow2:
          document.querySelector('input[data-je-row="2"][data-je-field="credit"]')?.value || '',
      }));
      const pasteProblemRowsKept =
        (await rowCount(page)) >= 3 && problemValues.unmatchedAccount === 'NO-SUCH-ACCOUNT';
      const pasteProblemRowsHighlighted = (await page.locator(`${ROW_SEL}--problem`).count()) === 2;
      const pasteProblemNotAutoBalanced =
        problemValues.rawCreditRow2 === 'not-a-number' &&
        problemNotice.includes('Highlighted rows were kept as-is; nothing was auto-balanced');

      // Optional Ctrl+Enter posting rehearsal (leaves the create page on success,
      // so it runs last). Requires an isolated database and valid accounts.
      let ctrlEnterPosted = null;
      if (POST_ON_ENTER) {
        await pasteTsv(page, validTsv, validNoticePredicate, null);
        await page.locator(`${ROW_SEL} input[data-je-row="0"][data-je-field="debit"]`).click();
        await page.keyboard.press('Control+Enter');
        await page.waitForFunction(
          () => location.pathname === '/journal-entry',
          null,
          { timeout: 20000 }
        );
        ctrlEnterPosted = true;
      }

      return {
        inputRoundTripMs: Math.round(median(usable) * 100) / 100,
        sampleCount: usable.length,
        samplesMs: rounded,
        altNAddLineMs: round1(gridAltN.ms),
        globalAltNAddLineMs: round1(globalAltN.ms),
        altNFromGridAddsOneRow: gridAltN.value === beforeGridAltN + 1 && afterGridAltN === beforeGridAltN + 1,
        altNFromHeaderAddsOneRow:
          globalAltN.value === beforeGlobalAltN + 1 && afterGlobalAltN === beforeGlobalAltN + 1,
        enterMovedToNextRowDebit,
        f2FocusedFirstAccount,
        escClosedOverlay,
        ctrlSDraftMs: round1(ctrlS.ms),
        ctrlSSavedDraft: Boolean(draftKey) && draftSaved.includes('Draft saved in this browser (not posted)'),
        draftRestored,
        pasteValidMs: Math.round(pasteValidMs),
        pasteValidNoProblem,
        pasteValidBalanced,
        pasteProblemMs: Math.round(pasteProblemMs),
        pasteProblemRowsKept,
        pasteProblemRowsHighlighted,
        pasteProblemNotAutoBalanced,
        ...(ctrlEnterPosted === null ? {} : { ctrlEnterPosted }),
        accountsUsed: { debit: DEBIT_ACCOUNT, credit: CREDIT_ACCOUNT },
      };
    } finally {
      await context.close().catch(() => {});
    }
  });
});
