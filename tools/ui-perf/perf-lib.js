'use strict';

/**
 * Shared Playwright harness for the Phase 1 UI performance scenarios.
 *
 * Design: TRALANZ_PHASE1_DESIGN.md section 4 / section 9, measurement method
 * absorbed from the Phase 0 L4 script (performance entries + DOM stability
 * polling, never fixed sleeps).
 *
 * Env vars:
 *   CITUS_PERF_BASE_URL   app under test (default http://127.0.0.1:3000)
 *   CITUS_PERF_USER       email for authenticated scenarios (test account only)
 *   CITUS_PERF_PASSWORD   password for authenticated scenarios
 *   CITUS_PERF_OUT        override output path (default backend/.tmp/phase1-baseline/<date>/perf.json)
 */

const fs = require('fs');
const path = require('path');

const REPO_ROOT = path.resolve(__dirname, '..', '..');
const THRESHOLDS_FILE = path.join(__dirname, 'thresholds.json');

function requirePlaywright() {
  try {
    return require('playwright');
  } catch {
    console.error('[ui-perf] Cannot resolve the npm package "playwright".');
    console.error('  Local : npm install --prefix tools/ui-perf && npx --prefix tools/ui-perf playwright install chromium');
    console.error('  Remote: NODE_PATH=/opt/perf-audit/node_modules node tools/ui-perf/<script>.js');
    process.exit(2);
  }
}

function dateStamp(d = new Date()) {
  const pad = (n) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
}

function baseUrl() {
  return (process.env.CITUS_PERF_BASE_URL || 'http://127.0.0.1:3000').replace(/\/+$/, '');
}

function outPath() {
  return (
    process.env.CITUS_PERF_OUT ||
    path.join(REPO_ROOT, 'backend', '.tmp', 'phase1-baseline', dateStamp(), 'perf.json')
  );
}

function thresholdsFor(scenario) {
  const doc = JSON.parse(fs.readFileSync(THRESHOLDS_FILE, 'utf8'));
  const limits = doc.scenarios && doc.scenarios[scenario];
  if (!limits) throw new Error(`no thresholds configured for scenario "${scenario}"`);
  return limits;
}

function requireCredentials() {
  const user = process.env.CITUS_PERF_USER || '';
  const password = process.env.CITUS_PERF_PASSWORD || '';
  if (!user || !password) {
    console.error('[ui-perf] This scenario needs an authenticated session.');
    console.error('  Set CITUS_PERF_USER and CITUS_PERF_PASSWORD to a non-production test account.');
    console.error('  (An isolated/local environment is expected — do not inject accounts into production.)');
    process.exit(2);
  }
  return { user, password };
}

async function withBrowser(fn) {
  const { chromium } = requirePlaywright();
  const browser = await chromium.launch({ headless: true });
  try {
    return await fn(browser);
  } finally {
    await browser.close().catch(() => {});
  }
}

async function createPage(browser) {
  const context = await browser.newContext({ viewport: { width: 1440, height: 900 } });
  const page = await context.newPage();
  return { context, page };
}

/**
 * Sign in through the real login form. Retries the fill+click until the
 * Blazor Server circuit is up and the app leaves the sign-in route.
 */
async function login(page, creds, { timeoutMs = 20000 } = {}) {
  await page.goto(`${baseUrl()}/`, { waitUntil: 'load' });
  await page.waitForSelector('form.sys-login__form input[type="email"]', { timeout: timeoutMs });
  const deadline = Date.now() + timeoutMs;
  let lastErr = null;
  while (Date.now() < deadline) {
    try {
      await page.fill('form.sys-login__form input[type="email"]', creds.user);
      await page.fill('form.sys-login__form input[type="password"]', creds.password);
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
  throw new Error(`login did not leave the sign-in page within ${timeoutMs}ms: ${lastErr && lastErr.message}`);
}

/**
 * Poll the DOM node count until it is unchanged for `samples` consecutive
 * readings (~samples-1 * intervalMs). Mirrors the Phase 0 / audit method.
 */
async function waitDomStable(page, { samples = 4, intervalMs = 75, timeoutMs = 20000 } = {}) {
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
    if (stable >= samples - 1) {
      return { waitMs: Date.now() - start, domNodes: nodes };
    }
    await page.waitForTimeout(intervalMs);
  }
  throw new Error(`DOM did not stabilise within ${timeoutMs}ms`);
}

async function collectTimings(page) {
  return page.evaluate(() => {
    const nav = performance.getEntriesByType('navigation')[0] || {};
    const fcp = performance.getEntriesByName('first-contentful-paint')[0];
    const round = (v) => (typeof v === 'number' && Number.isFinite(v) ? Math.round(v) : null);
    return {
      ttfbMs:
        typeof nav.requestStart === 'number' && typeof nav.responseStart === 'number'
          ? Math.round(nav.responseStart - nav.requestStart)
          : null,
      fcpMs: fcp ? round(fcp.startTime) : null,
      domInteractiveMs: round(nav.domInteractive),
      dclMs: round(nav.domContentLoadedEventEnd),
      loadEventMs: round(nav.loadEventEnd),
      domNodes: document.querySelectorAll('*').length,
      title: document.title,
      path: location.pathname,
    };
  });
}

/**
 * Full-page navigation measurement (page.goto): wall time from call start
 * until the ready selector is present (when given) and the DOM node count
 * has stabilised.
 */
async function measurePageLoad(
  page,
  url,
  { readySelector = null, samples = 4, intervalMs = 75, timeoutMs = 20000 } = {}
) {
  const t0 = Date.now();
  await page.goto(url, { waitUntil: 'load', timeout: timeoutMs });
  let readyCount = null;
  if (readySelector) {
    const found = await page
      .waitForSelector(readySelector, { timeout: timeoutMs })
      .then(() => true)
      .catch(() => false);
    readyCount = found ? await page.locator(readySelector).count() : 0;
  }
  const stable = await waitDomStable(page, { samples, intervalMs, timeoutMs });
  const totalMs = Date.now() - t0;
  const timings = await collectTimings(page);
  return {
    totalMs,
    stableWaitMs: stable.waitMs,
    readyCount,
    ...timings,
  };
}

/**
 * In-app route switch: click a nav link and wait for the expected pathname,
 * optional ready selector, and DOM stability. No full page reload happens on
 * Blazor Server navigation, so this is the "页面切换" metric.
 */
async function measureRouteSwitch(
  page,
  { linkSelector, expectPath, readySelector = null, expandCollapsedSections = false, samples = 4, intervalMs = 75, timeoutMs = 20000 } = {}
) {
  let link = page.locator(linkSelector).first();
  if (expandCollapsedSections && !(await link.isVisible().catch(() => false))) {
    const toggles = page.locator('.citus-nav-menu__group-title[aria-expanded="false"]');
    const n = await toggles.count();
    for (let i = 0; i < n; i++) {
      await toggles.nth(i).click().catch(() => {});
    }
    link = page.locator(linkSelector).first();
  }
  const t0 = Date.now();
  await link.click({ timeout: timeoutMs });
  await page.waitForFunction((expected) => location.pathname === expected, expectPath, { timeout: timeoutMs });
  let readyCount = null;
  if (readySelector) {
    const found = await page
      .waitForSelector(readySelector, { timeout: timeoutMs })
      .then(() => true)
      .catch(() => false);
    readyCount = found ? await page.locator(readySelector).count() : 0;
  }
  const stable = await waitDomStable(page, { samples, intervalMs, timeoutMs });
  const totalMs = Date.now() - t0;
  const timings = await collectTimings(page);
  return { totalMs, stableWaitMs: stable.waitMs, readyCount, ...timings };
}

function evaluate(metrics, limits) {
  const checks = Object.entries(limits).map(([metric, limit]) => {
    const actual = metrics[metric];
    const hasValue = typeof actual === 'number' && Number.isFinite(actual);
    return {
      metric,
      limit,
      actual: hasValue ? actual : null,
      passed: hasValue && actual <= limit,
      ...(hasValue ? {} : { note: 'metric missing' }),
    };
  });
  return { checks, passed: checks.every((c) => c.passed) };
}

/** Merge one scenario into the shared perf.json, keeping a delta vs the prior run. */
function writeResult(scenario, result) {
  const out = outPath();
  let doc = { generatedAt: null, baseUrl: baseUrl(), scenarios: {} };
  if (fs.existsSync(out)) {
    try {
      const parsed = JSON.parse(fs.readFileSync(out, 'utf8'));
      if (parsed && typeof parsed === 'object') doc = { ...doc, ...parsed };
    } catch {
      /* corrupt file -> start fresh rather than fail the measurement */
    }
  }
  doc.scenarios = doc.scenarios || {};
  const prior = doc.scenarios[scenario];
  const previous =
    prior && prior.metrics
      ? { capturedAt: prior.capturedAt || null, metrics: prior.metrics }
      : null;

  const record = { ...result, capturedAt: new Date().toISOString(), previous };
  if (previous) {
    const deltas = {};
    for (const [k, v] of Object.entries(result.metrics)) {
      const before = previous.metrics[k];
      if (typeof v === 'number' && typeof before === 'number') {
        deltas[k] = Math.round((v - before) * 100) / 100;
      }
    }
    record.deltas = deltas;
  }

  doc.generatedAt = new Date().toISOString();
  doc.baseUrl = baseUrl();
  doc.scenarios[scenario] = record;

  fs.mkdirSync(path.dirname(out), { recursive: true });
  fs.writeFileSync(out, JSON.stringify(doc, null, 2) + '\n');
  return { out, record };
}

function printReport(scenario, record, out) {
  console.log(`[ui-perf] ${scenario}: ${record.passed ? 'PASS' : 'FAIL'}`);
  for (const c of record.checks) {
    console.log(`  ${c.passed ? 'ok  ' : 'FAIL'} ${c.metric} = ${c.actual} (limit <= ${c.limit})`);
  }
  if (record.deltas && Object.keys(record.deltas).length > 0) {
    console.log(`  delta vs previous: ${JSON.stringify(record.deltas)}`);
  }
  console.log(`  output: ${path.relative(REPO_ROOT, out)}`);
}

/**
 * Entry point used by every scenario script: run, compare against
 * thresholds.json, persist to perf.json, exit non-zero on breach (1) or
 * crash / missing dependency (2).
 */
async function runScenario(scenario, fn) {
  try {
    const metrics = await fn();
    const limits = thresholdsFor(scenario);
    const { checks, passed } = evaluate(metrics, limits);
    const { out, record } = writeResult(scenario, { metrics, thresholds: limits, checks, passed });
    printReport(scenario, record, out);
    process.exitCode = passed ? 0 : 1;
  } catch (err) {
    console.error(`[ui-perf] ${scenario} crashed: ${err && err.stack ? err.stack : err}`);
    process.exitCode = 2;
  }
}

module.exports = {
  REPO_ROOT,
  baseUrl,
  outPath,
  requireCredentials,
  requirePlaywright,
  withBrowser,
  createPage,
  login,
  waitDomStable,
  collectTimings,
  measurePageLoad,
  measureRouteSwitch,
  runScenario,
};
