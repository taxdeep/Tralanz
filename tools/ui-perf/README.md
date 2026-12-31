# tools/ui-perf — Phase 1 UI performance scenarios

Playwright scenarios backing the performance table in
`TRALANZ_PHASE1_DESIGN.md` §9. They replace the one-off script that lived
only in the gitignored `backend/.tmp/phase0-baseline/2026-12-27/`.

| Script | Scenario | Budget (`thresholds.json`) | Requires login |
|---|---|---|---|
| `login.js` | Login page FCP, cold + warm | `fcpColdMs <= 300`, `fcpWarmMs <= 200` | no |
| `coa.js` | First load of `/chart-of-accounts` | `loadMs <= 600` | yes |
| `je.js` | First load of `/journal-entry/new` | `loadMs <= 600` | yes |
| `paybills.js` | In-app route switch to `/pay-bills` | `switchMs <= 500` | yes |
| `hotkeys.js` | JE input round-trip + P1.3 hotkey/draft/paste rehearsal | `inputRoundTripMs <= 25`, `altNAddLineMs <= 300`, `ctrlSDraftMs <= 300`, `pasteValidMs <= 500`, `pasteProblemMs <= 500` | yes |

## Run

```bash
# one scenario
node tools/ui-perf/login.js

# all scenarios
node tools/ui-perf/run.js
node tools/ui-perf/run.js --only login,coa
```

Environment variables:

| Variable | Default | Meaning |
|---|---|---|
| `CITUS_PERF_BASE_URL` | `http://127.0.0.1:3000` | App under test |
| `CITUS_PERF_USER` / `CITUS_PERF_PASSWORD` | — | **Test account** for authenticated scenarios. Use a local/isolated environment; do not inject accounts into production. |
| `CITUS_PERF_OUT` | `backend/.tmp/phase1-baseline/<YYYY-MM-DD>/perf.json` | Output file |
| `CITUS_PERF_DEBIT_ACCOUNT` / `CITUS_PERF_CREDIT_ACCOUNT` | `1000` / `2000` | Exact active, manual-posting-enabled account codes for the valid TSV paste in `hotkeys.js` |
| `CITUS_PERF_POST_ON_ENTER` | unset | Set `1` to end `hotkeys.js` with a real Ctrl+Enter posting (isolated DB only) |

`playwright` resolution: either `npm install --prefix tools/ui-perf` locally, or
point `NODE_PATH` at an existing install (Phase 0 ran on the server with
`NODE_PATH=/opt/perf-audit/node_modules`). Missing `playwright` or missing
credentials exit with code **2**; a budget breach exits **1**; pass exits **0**.

## Output — `perf.json`

Every scenario merges one entry into the shared `perf.json`:

```json
{
  "generatedAt": "…",
  "baseUrl": "http://127.0.0.1:3000",
  "scenarios": {
    "login": {
      "capturedAt": "…",
      "metrics": { "fcpColdMs": 248, "fcpWarmMs": 152, "ttfbColdMs": 9, "wallColdMs": 1107 },
      "thresholds": { "fcpColdMs": 300, "fcpWarmMs": 200 },
      "checks": [{ "metric": "fcpColdMs", "limit": 300, "actual": 248, "passed": true }],
      "passed": true,
      "previous": { "capturedAt": "…", "metrics": { … } },
      "deltas": { "fcpColdMs": 4 }
    }
  }
}
```

`backend/.tmp/` is gitignored: numbers are evidence per batch, the summary goes
into the Phase 1 sign-off.

## Measurement definitions (no fixed sleeps)

- **FCP / TTFB** — the `first-contentful-paint` and `navigation` performance
  entries read after `load` + `networkidle`. `login.js` runs two fresh browser
  contexts in one browser session: run 0 = cold, run 1 = warm (server/GC warm),
  the same method as the Phase 0 L4 baseline (248 / 152 ms).
- **`loadMs`** (`coa.js`, `je.js`) — wall time from `page.goto` start until the
  page's ready selector exists **and** the DOM node count is unchanged across
  4 consecutive samples (75 ms apart). `interactiveMs` records the same
  ready+stable point; `domInteractiveMs` is the browser navigation-timing
  `domInteractive` value. `perf.json` carries `fcpMs`, `ttfbMs`, `domNodes`
  alongside so a regression can be attributed.
- **`switchMs`** (`paybills.js`) — Blazor in-app navigation: from clicking the
  sidebar link until `location.pathname === '/pay-bills'` and the DOM is stable.
  Also records `interactiveMs`, `landingMs`, `fcpMs`, `ttfbMs`, `domInteractiveMs`.
- **`inputRoundTripMs`** (`hotkeys.js`) — in-page `keydown` → totals-panel
  MutationObserver delta (Blazor Server round-trip); first (focus) sample
  dropped, median of the rest reported. Blazor's `value`-attribute diff does
  not reliably rewrite the attribute on `@oninput`, so the totals panel is the
  observable render signal.
- **P1.3 rehearsal** (`hotkeys.js`) — real key events and a synthetic
  `ClipboardEvent('paste')` carrying TSV verify: Alt+N from a grid cell and
  from a header field (each adds exactly one row), Enter navigation to the
  next row's debit cell, F2 account focus, Esc overlay dismissal, Ctrl+S
  company-scoped browser draft + Restore draft, valid 2-row balanced TSV
  paste, problem-row TSV paste (unmatched account + invalid amount kept,
  highlighted, never auto-balanced), and optional Ctrl+Enter posting.

## Notes / limits

- Authenticated scenarios were added in P1.1 while only the unauthenticated
  `login.js` could be executed against the live environment (no test account
  is provisioned — Phase 0's temporary perf account was deleted after the
  audit). Run them against a local/isolated instance with a test account; the
  first real run also validates the selectors (`a.citus-nav-menu__link[href="pay-bills"]`,
  `.citus-journal-lines__amount-input`).
- `hotkeys.js` gained the P1.3 hotkey/draft/paste rehearsal on 2026-12-29 and
  was executed end-to-end against an isolated P1.3 instance (never against
  production with an injected account): `inputRoundTripMs` 22 ms, Alt+N
  49/48 ms, Ctrl+S 60 ms, valid/problem paste 41/37 ms; all rehearsal
  assertions true including Ctrl+Enter posting.
- P1.6 (2026-12-29) added `interactiveMs` / `domInteractiveMs` to the scenarios
  and ran an EQ-vs-P1.6 A/B on an isolated instance (same host/DB/account,
  services warmed before measuring): login FCP 240/120 ms, CoA 1337 ms
  (−38 ms vs EQ), JE 1434 ms (−398 ms), PayBills 496 ms (+7 ms), hotkeys
  round-trip 20.9 ms and all rehearsal assertions true. CoA/JE still exceed the
  600 ms budget on the isolated VM because Blazor Server hydration dominates
  (fcp ≈108 ms); see `TRALANZ_PHASE1_DESIGN.md` §8.2 and the gitignored evidence
  `backend/.tmp/phase1-baseline/2026-12-29/perf-p16-ab.json`.
- **2026-12-31 isolated re-run (Phase 2 closure, clone DB `citus_p27_ui`)**:
  login 132/140 ms (PASS), CoA 1320 ms (FAIL vs 600, P1.6 1337), JE 992 ms
  (FAIL vs 600, P1.6 1434, −30.8%), PayBills 386 ms (PASS), hotkeys
  round-trip 18.2 ms / Alt+N 47 ms / Ctrl+S 112 ms / valid paste 82 ms /
  problem paste 55 ms (PASS; a second run with `CITUS_PERF_POST_ON_ENTER=1`
  re-ran the same rehearsal plus Ctrl+Enter posting: 17.8 / 48 / 59 / 57 / 56 ms,
  all assertions true). Evidence:
  `backend/.tmp/phase1-baseline/2026-12-31/perf*.json` (gitignored).
  - **`paybills.js` ready-marker fix**: the old marker `table.citus-data-table`
    is only rendered by the Pay Bills page after a vendor with open bills is
    chosen, so on a fresh page it never appears and `waitForSelector` falls
    back to its 20 s timeout (first P2 run recorded 20359 ms, kept in
    `perf-pass1-invalid-paybills.json`). The scenario now waits for
    `.tz-doc-totals-panel`, which the document canvas renders unconditionally.
    The P1.6 figure (496 ms, `tableRows: 1`) was taken with the old marker and
    is not directly comparable; 386 ms is the first measurement against a
    stable page marker. `tableRows` was renamed `readyMarkers`.
  - The JE review list SQL p95 finding (correlated `ledger_entries` subquery
    under RLS) is recorded in `P2-SIGN-OFF.md` appendix A rather than here; the
    `je.js` scenario measures the New Journal Entry editor page, not the list.
- Playwright is intentionally **not** wired into the pre-push hook (too slow,
  needs a browser). Run per batch locally + full run at phase end.
