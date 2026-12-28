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
| `hotkeys.js` | JE amount-input round-trip (median) | `inputRoundTripMs <= 25` | yes |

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
  4 consecutive samples (75 ms apart).
- **`switchMs`** (`paybills.js`) — Blazor in-app navigation: from clicking the
  sidebar link until `location.pathname === '/pay-bills'` and the DOM is stable.
- **`inputRoundTripMs`** (`hotkeys.js`) — in-page `keydown` → `value` attribute
  MutationObserver delta (Blazor Server round-trip); first (focus) sample
  dropped, median of the rest reported.

## Notes / limits

- Authenticated scenarios were added in P1.1 while only the unauthenticated
  `login.js` could be executed against the live environment (no test account
  is provisioned — Phase 0's temporary perf account was deleted after the
  audit). Run them against a local/isolated instance with a test account; the
  first real run also validates the selectors (`a.citus-nav-menu__link[href="pay-bills"]`,
  `.citus-journal-lines__amount-input`).
- `hotkeys.js` will gain the P1.3 hotkey/paste trigger timings when that layer
  lands; the input round-trip budget is the shared latency floor.
- Playwright is intentionally **not** wired into the pre-push hook (too slow,
  needs a browser). Run per batch locally + full run at phase end.
