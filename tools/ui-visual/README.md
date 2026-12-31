# tools/ui-visual — Phase 1 visual regression capture

Counterpart of `tools/ui-perf/` for pixel regression (TRALANZ_PHASE1_DESIGN.md §4).

`capture.js` re-shoots the pages that make up `visual-baseline/`
(1440x900 viewport, full page + viewport shot), diffs each shot pixel-exact
against its baseline PNG (computed in Chromium via a canvas — no extra npm
dependency), and writes:

```
backend/.tmp/phase1-baseline/<YYYY-MM-DD>/visual/
  current/<page>.png              fresh full-page shot
  current/<page>-viewport.png     fresh 1440x900 shot
  diff/<page>.diff.png            changed pixels in red over the baseline (only when changed)
  visual.json                     per-page diffPercent + pass/fail
```

## Run

```bash
# login page only (no credentials needed)
node tools/ui-visual/capture.js --pages login

# everything (needs a test account; see tools/ui-perf/README.md)
CITUS_PERF_USER=... CITUS_PERF_PASSWORD=... node tools/ui-visual/capture.js

# declare the pages a batch is allowed to change
node tools/ui-visual/capture.js --allow chart-of-accounts,invoices
```

Options: `--pages a,b`, `--allow a,b`, `--out <dir>`, `--base <url>`,
`--tolerance <percent>` (default `0`).

Parameterised pages (`journal-entry-review`, `convert-to-expense`) read a record
id from the isolated dataset: `CITUS_VISUAL_JOURNAL_ENTRY_ID` and
`CITUS_VISUAL_PURCHASE_ORDER_ID`. When the variable is unset the page is
reported as `SKIP` (entry `status: "skipped"`, `passed: true`) instead of
failing the run.

Each authenticated page signs in with a fresh browser context, and `/auth/login`
is rate limited to 5 attempts per 60 s per IP. Set
`CITUS_VISUAL_LOGIN_INTERVAL_MS=12500` when a full batch runs against one
isolated instance so the paced sign-ins stay under the limit.

Exit codes: `0` all non-intended pages diff to `<= tolerance` (or are allowed),
`1` at least one non-intended page changed, `2` environment error (missing
`playwright`, missing credentials for authenticated pages).

## Page list (mirrors `visual-baseline/`)

| name | route | auth |
|---|---|---|
| `login` | `/` | no |
| `dashboard` | `/dashboard` | yes |
| `chart-of-accounts` | `/chart-of-accounts` | yes |
| `invoices` | `/invoices` | yes |
| `bills` | `/bills` | yes |
| `customers` | `/customers` | yes |
| `vendors` | `/vendors` | yes |
| `journal-entry` | `/journal-entry/new` | yes |
| `pay-bills` | `/pay-bills` | yes |
| `reconciliation` | `/reconciliation` | yes |
| `reports` | `/reports` | yes |
| `receive-payment` | `/receive-payment` | yes |
| `journal-entry-review` | `/journal-entry/review/{id}` (`CITUS_VISUAL_JOURNAL_ENTRY_ID`) | yes |
| `convert-to-expense` | `/purchase-orders/{id}/convert-to-expense` (`CITUS_VISUAL_PURCHASE_ORDER_ID`) | yes |
| `settings-custom-fields` | `/settings/custom-fields` | yes |
| `settings-jobs` | `/settings/jobs` | yes |
| `settings-api-keys` | `/settings/api-keys` | yes |
| `settings-webhooks` | `/settings/webhooks` | yes |
| `settings-imports` | `/settings/imports` | yes |
| `settings-imports-new` | `/settings/imports/new` | yes |

> The P1.2 pages (`receive-payment`, `journal-entry-review`, `convert-to-expense`)
> and the six P2 Settings pages joined the list when the P2 UI exceptions were
> closed; their first baselines were captured in the isolated clone instance on
> 2026-12-31. `convert-to-expense` reads an AP purchase order
> (`ap_purchase_orders`, via `/accounting/ap/purchase-orders/{id}`), so its
> baseline was captured in a later 2026-12-31 isolated batch with a synthetic
> PO fixture. The list is now 20 pages / 40 baseline PNGs.

## Rule

> Non-intended pages: diff must be `0%` (and dimensions equal). Intended pages
> (`--allow`): reported as `MANUAL` — the diff PNG is generated and needs a
> human confirmation before the batch is accepted.

Caveats recorded in the design: baselines were captured on 2026-12-14 against
the then-deployed data. Pages whose content depends on live business data
(dashboard / reports / list counts) can drift when data changes — compare
against the same data snapshot, or rerun with `--allow` and confirm the diff
shows only data, not layout.
