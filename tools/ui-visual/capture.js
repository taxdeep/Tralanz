'use strict';

/**
 * tools/ui-visual/capture.js — Phase 1 visual regression capture + diff.
 *
 * Design: TRALANZ_PHASE1_DESIGN.md §4.
 *   - Re-shoot the page list of the existing `visual-baseline/` (1440x900,
 *     full page + viewport) into `backend/.tmp/phase1-baseline/<date>/visual/`.
 *   - Diff each shot against its baseline PNG (pixel-exact, computed in
 *     Chromium via a canvas — no extra npm dependencies).
 *   - Rule: non-intended pages must diff to 0%; intended pages (--allow) are
 *     written out for manual confirmation and do not fail the run.
 *
 * Usage:
 *   node tools/ui-visual/capture.js [--pages login,coa] [--allow chart-of-accounts]
 *                                   [--out <dir>] [--base <url>] [--tolerance 0]
 *
 * Env (same as tools/ui-perf):
 *   CITUS_VISUAL_BASE_URL or CITUS_PERF_BASE_URL, CITUS_PERF_USER, CITUS_PERF_PASSWORD
 */

const fs = require('fs');
const path = require('path');

const REPO_ROOT = path.resolve(__dirname, '..', '..');
const BASELINE_DIR = path.join(REPO_ROOT, 'visual-baseline');

/** Page list mirrors visual-baseline/*.png (captured 2026-12-14, 1440x900). */
const PAGES = [
  { name: 'login', path: '/', auth: false },
  { name: 'dashboard', path: '/dashboard', auth: true },
  { name: 'chart-of-accounts', path: '/chart-of-accounts', auth: true },
  { name: 'invoices', path: '/invoices', auth: true },
  { name: 'bills', path: '/bills', auth: true },
  { name: 'customers', path: '/customers', auth: true },
  { name: 'vendors', path: '/vendors', auth: true },
  { name: 'journal-entry', path: '/journal-entry/new', auth: true },
  { name: 'pay-bills', path: '/pay-bills', auth: true },
  { name: 'reconciliation', path: '/reconciliation', auth: true },
  { name: 'reports', path: '/reports', auth: true },
  // Phase 1 P1.2 pages (tz-doc skeleton) — added when closing the P2 UI exceptions.
  { name: 'receive-payment', path: '/receive-payment', auth: true },
  {
    name: 'journal-entry-review',
    path: () => `/journal-entry/review/${process.env.CITUS_VISUAL_JOURNAL_ENTRY_ID}`,
    auth: true,
    env: 'CITUS_VISUAL_JOURNAL_ENTRY_ID',
  },
  {
    name: 'convert-to-expense',
    path: () => `/purchase-orders/${process.env.CITUS_VISUAL_PURCHASE_ORDER_ID}/convert-to-expense`,
    auth: true,
    env: 'CITUS_VISUAL_PURCHASE_ORDER_ID',
  },
  // Phase 2 Settings pages (P2.1–P2.5) — first baselines captured when closing the P2 UI exceptions.
  { name: 'settings-custom-fields', path: '/settings/custom-fields', auth: true },
  { name: 'settings-jobs', path: '/settings/jobs', auth: true },
  { name: 'settings-api-keys', path: '/settings/api-keys', auth: true },
  { name: 'settings-webhooks', path: '/settings/webhooks', auth: true },
  { name: 'settings-imports', path: '/settings/imports', auth: true },
  { name: 'settings-imports-new', path: '/settings/imports/new', auth: true },
];

function parseArgs(argv) {
  const args = { pages: null, allow: new Set(), out: null, base: null, tolerance: 0, loginIntervalMs: Number(process.env.CITUS_VISUAL_LOGIN_INTERVAL_MS || 0) };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--pages' && argv[i + 1]) args.pages = argv[++i].split(',').map((s) => s.trim()).filter(Boolean);
    else if (a === '--allow' && argv[i + 1]) args.allow = new Set(argv[++i].split(',').map((s) => s.trim()).filter(Boolean));
    else if (a === '--out' && argv[i + 1]) args.out = argv[++i];
    else if (a === '--base' && argv[i + 1]) args.base = argv[++i];
    else if (a === '--tolerance' && argv[i + 1]) args.tolerance = Number(argv[++i]);
  }
  return args;
}

function dateStamp(d = new Date()) {
  const pad = (n) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
}

function requirePlaywright() {
  try {
    return require('playwright');
  } catch {
    console.error('[ui-visual] Cannot resolve the npm package "playwright".');
    console.error('  Local : npm install --prefix tools/ui-perf (shares tools/ui-perf/node_modules)');
    console.error('  Remote: NODE_PATH=/opt/perf-audit/node_modules node tools/ui-visual/capture.js');
    process.exit(2);
  }
}

const { chromium } = requirePlaywright();

const args = parseArgs(process.argv.slice(2));
const baseUrl = (args.base || process.env.CITUS_VISUAL_BASE_URL || process.env.CITUS_PERF_BASE_URL || 'http://127.0.0.1:3000').replace(/\/+$/, '');
const outDir = args.out ? path.resolve(args.out) : path.join(REPO_ROOT, 'backend', '.tmp', 'phase1-baseline', dateStamp(), 'visual');
const selected = args.pages && args.pages.length > 0 ? PAGES.filter((p) => args.pages.includes(p.name)) : PAGES;

if (selected.length === 0) {
  console.error(`[ui-visual] no known pages selected (known: ${PAGES.map((p) => p.name).join(', ')})`);
  process.exit(2);
}
if (selected.some((p) => p.auth) && (!process.env.CITUS_PERF_USER || !process.env.CITUS_PERF_PASSWORD)) {
  console.error('[ui-visual] Authenticated pages need CITUS_PERF_USER / CITUS_PERF_PASSWORD (test account, isolated environment).');
  console.error('  Only the unauthenticated login page can run without credentials: --pages login');
  process.exit(2);
}

// Parameterised pages (journal-entry-review / convert-to-expense) need a record id
// from the isolated dataset; without the env var they are skipped, not failed.
const runnable = [];
const skipped = [];
for (const def of selected) {
  const resolvedPath = typeof def.path === 'function' ? def.path() : def.path;
  if (def.env && !process.env[def.env]) {
    skipped.push({ page: def.name, path: null, intended: false, status: 'skipped', passed: true, note: `requires env ${def.env}` });
    continue;
  }
  runnable.push({ def, path: resolvedPath });
}

async function login(page) {
  await page.goto(`${baseUrl}/`, { waitUntil: 'load' });
  await page.waitForSelector('form.sys-login__form input[type="email"]', { timeout: 20000 });
  const deadline = Date.now() + 20000;
  let lastErr = null;
  while (Date.now() < deadline) {
    try {
      await page.fill('form.sys-login__form input[type="email"]', process.env.CITUS_PERF_USER);
      await page.fill('form.sys-login__form input[type="password"]', process.env.CITUS_PERF_PASSWORD);
      await page.click('form.sys-login__form button[type="submit"]');
      await page.waitForFunction(
        () => {
          const p = location.pathname;
          return p !== '/' && p !== '/login' && document.querySelector('form.sys-login__form') === null;
        },
        { timeout: 4000 }
      );
      return;
    } catch (err) {
      lastErr = err;
      await page.waitForTimeout(400);
    }
  }
  throw new Error(`login did not leave the sign-in page: ${lastErr && lastErr.message}`);
}

async function waitDomStable(page, { samples = 4, intervalMs = 75, timeoutMs = 15000 } = {}) {
  const start = Date.now();
  let last = -1;
  let stable = 0;
  while (Date.now() - start < timeoutMs) {
    const nodes = await page.evaluate(() => document.querySelectorAll('*').length);
    if (nodes > 0 && nodes === last) stable += 1;
    else {
      stable = 0;
      last = nodes;
    }
    if (stable >= samples - 1) return;
    await page.waitForTimeout(intervalMs);
  }
  throw new Error('DOM did not stabilise in time');
}

/** Pixel-exact diff of two PNG buffers, executed inside Chromium's canvas. */
async function diffImages(page, baselineBuf, currentBuf) {
  const result = await page.evaluate(
    async ({ a, b }) => {
      const load = (src) =>
        new Promise((resolve, reject) => {
          const img = new Image();
          img.onload = () => resolve(img);
          img.onerror = () => reject(new Error('image decode failed'));
          img.src = src;
        });
      const [imgA, imgB] = await Promise.all([load(a), load(b)]);
      const w = Math.min(imgA.naturalWidth, imgB.naturalWidth);
      const h = Math.min(imgA.naturalHeight, imgB.naturalHeight);
      const canvasA = document.createElement('canvas');
      canvasA.width = w;
      canvasA.height = h;
      const ctxA = canvasA.getContext('2d', { willReadFrequently: true });
      ctxA.drawImage(imgA, 0, 0);
      const canvasB = document.createElement('canvas');
      canvasB.width = w;
      canvasB.height = h;
      const ctxB = canvasB.getContext('2d', { willReadFrequently: true });
      ctxB.drawImage(imgB, 0, 0);
      const dataA = ctxA.getImageData(0, 0, w, h).data;
      const dataB = ctxB.getImageData(0, 0, w, h).data;
      const out = ctxB.createImageData(w, h);
      let changed = 0;
      for (let i = 0; i < dataA.length; i += 4) {
        const dr = Math.abs(dataA[i] - dataB[i]);
        const dg = Math.abs(dataA[i + 1] - dataB[i + 1]);
        const db = Math.abs(dataA[i + 2] - dataB[i + 2]);
        if (dr !== 0 || dg !== 0 || db !== 0) {
          changed += 1;
          out.data[i] = 255;
          out.data[i + 1] = 0;
          out.data[i + 2] = 0;
          out.data[i + 3] = 255;
        } else {
          out.data[i] = dataA[i];
          out.data[i + 1] = dataA[i + 1];
          out.data[i + 2] = dataA[i + 2];
          out.data[i + 3] = 255;
        }
      }
      ctxB.putImageData(out, 0, 0);
      return {
        baselineWidth: imgA.naturalWidth,
        baselineHeight: imgA.naturalHeight,
        currentWidth: imgB.naturalWidth,
        currentHeight: imgB.naturalHeight,
        comparedPixels: w * h,
        changedPixels: changed,
        diffPercent: w * h === 0 ? 0 : (changed / (w * h)) * 100,
        diffPng: changed > 0 ? canvasB.toDataURL('image/png') : null,
      };
    },
    {
      a: 'data:image/png;base64,' + baselineBuf.toString('base64'),
      b: 'data:image/png;base64,' + currentBuf.toString('base64'),
    }
  );
  return result;
}

function writeDataUrl(filePath, dataUrl) {
  const base64 = dataUrl.slice(dataUrl.indexOf(',') + 1);
  fs.writeFileSync(filePath, Buffer.from(base64, 'base64'));
}

function rounded(v) {
  return Math.round(v * 100) / 100;
}

(async () => {
  fs.mkdirSync(path.join(outDir, 'current'), { recursive: true });
  fs.mkdirSync(path.join(outDir, 'diff'), { recursive: true });

  const browser = await chromium.launch({ headless: true });
  const results = [...skipped];

  try {
    for (const { def, path: pagePath } of runnable) {
      const context = await browser.newContext({
        viewport: { width: 1440, height: 900 },
        deviceScaleFactor: 1,
      });
      const page = await context.newPage();
      try {
        // /auth/login is rate limited to 5 attempts per 60s per IP; pace the per-page
        // logins when several authenticated pages run in one batch.
        if (def.auth && args.loginIntervalMs > 0) {
          await new Promise((resolve) => setTimeout(resolve, args.loginIntervalMs));
        }
        if (def.auth) await login(page);
        await page.goto(`${baseUrl}${pagePath}`, { waitUntil: 'load' });
        await page.waitForLoadState('networkidle', { timeout: 10000 }).catch(() => {});
        await waitDomStable(page);

        const currentFull = await page.screenshot({ fullPage: true });
        const currentViewport = await page.screenshot({ fullPage: false });
        fs.writeFileSync(path.join(outDir, 'current', `${def.name}.png`), currentFull);
        fs.writeFileSync(path.join(outDir, 'current', `${def.name}-viewport.png`), currentViewport);

        const entry = {
          page: def.name,
          path: pagePath,
          intended: args.allow.has(def.name),
          status: 'unknown',
        };

        const baselineFullPath = path.join(BASELINE_DIR, `${def.name}.png`);
        if (!fs.existsSync(baselineFullPath)) {
          entry.status = 'no-baseline';
          entry.passed = true;
          entry.note = `baseline not found: ${path.relative(REPO_ROOT, baselineFullPath)}`;
        } else {
          const baselineFull = fs.readFileSync(baselineFullPath);
          const diff = await diffImages(page, baselineFull, currentFull);
          entry.baseline = `${diff.baselineWidth}x${diff.baselineHeight}`;
          entry.current = `${diff.currentWidth}x${diff.currentHeight}`;
          entry.sizeMismatch =
            diff.baselineWidth !== diff.currentWidth || diff.baselineHeight !== diff.currentHeight;
          entry.changedPixels = diff.changedPixels;
          entry.comparedPixels = diff.comparedPixels;
          entry.diffPercent = rounded(diff.diffPercent);
          if (diff.diffPng) {
            const diffFile = path.join(outDir, 'diff', `${def.name}.diff.png`);
            writeDataUrl(diffFile, diff.diffPng);
            entry.diffFile = path.relative(REPO_ROOT, diffFile);
          }
          const withinTolerance = entry.diffPercent <= args.tolerance && !entry.sizeMismatch;
          if (entry.intended) {
            entry.status = 'manual';
            entry.passed = true;
            entry.needsManualConfirmation = !withinTolerance;
            entry.note = 'intended change — confirm visually against diff PNG';
          } else {
            entry.status = withinTolerance ? 'unchanged' : 'changed';
            entry.passed = withinTolerance;
          }
        }

        results.push(entry);
      } catch (err) {
        results.push({
          page: def.name,
          path: pagePath,
          intended: args.allow.has(def.name),
          status: 'error',
          passed: false,
          error: err && err.message ? err.message : String(err),
        });
      } finally {
        await context.close().catch(() => {});
      }
    }
  } finally {
    await browser.close().catch(() => {});
  }

  const summary = {
    generatedAt: new Date().toISOString(),
    baseUrl,
    baselineDir: path.relative(REPO_ROOT, BASELINE_DIR),
    tolerance: args.tolerance,
    allowed: [...args.allow],
    pages: results,
  };
  fs.writeFileSync(path.join(outDir, 'visual.json'), JSON.stringify(summary, null, 2) + '\n');

  console.log(`[ui-visual] baseline: ${path.relative(REPO_ROOT, BASELINE_DIR)}  output: ${path.relative(REPO_ROOT, outDir)}`);
  for (const r of results) {
    if (r.status === 'skipped') {
      console.log(`  SKIP       ${r.page}: ${r.note}`);
    } else if (r.status === 'error') {
      console.log(`  ERROR      ${r.page}: ${r.error}`);
    } else if (r.status === 'no-baseline') {
      console.log(`  NO-BASE    ${r.page}`);
    } else if (r.intended) {
      console.log(`  MANUAL     ${r.page}: diff ${r.diffPercent}%${r.sizeMismatch ? ' (size mismatch)' : ''}${r.needsManualConfirmation ? ' — review diff PNG' : ''}`);
    } else {
      console.log(`  ${r.passed ? 'PASS      ' : 'FAIL      '} ${r.page}: diff ${r.diffPercent}%${r.sizeMismatch ? ' (size mismatch ' + r.baseline + ' vs ' + r.current + ')' : ''}`);
    }
  }

  const failed = results.filter((r) => !r.passed);
  process.exitCode = failed.length > 0 ? 1 : 0;
})().catch((err) => {
  console.error(`[ui-visual] crashed: ${err && err.stack ? err.stack : err}`);
  process.exit(2);
});
