# Ledger integrity and report drift

Two read-only guards against data drift (figures that disagree between
places) and logic drift (the same figure computed differently after a code
change).

## Layer 1: daily integrity check

`Citus.ConsoleApp integrity-check [--company C000001] [--as-of yyyy-MM-dd] [--json] [--samples N]`

Run daily by `citus-integrity.timer` (04:00 UTC) through `citus-integrity.sh`.
The output goes to `/var/log/citus/integrity/integrity-<date>.txt`, and
`latest.txt` points at the newest run. The command exits 2 when it finds any
error.

| Check | Level | Meaning |
|---|---|---|
| `journal_unbalanced` | error | A posted entry's ledger rows do not balance in base currency |
| `ledger_lines_mismatch` | error | Ledger rows and entry lines carry different amounts (including lines with no ledger rows) |
| `journal_header_mismatch` | error | Header totals differ from the lines |
| `void_not_netted` | error | A voided or reversed entry is not cancelled, account by account, by its compensating entry |
| `cross_company_row` | error | A ledger row points at another company's entry or account |
| `trial_balance_unbalanced` | error | The Trial Balance report does not balance |
| `balance_sheet_unbalanced` | error | Assets differ from liabilities plus equity |
| `current_earnings_mismatch` | error | Balance Sheet current earnings differ from Profit and Loss net income to date |
| `journal_vs_trial_balance` | error | Journal report totals differ from Trial Balance postings |
| `ar_subledger_vs_gl` / `ap_subledger_vs_gl` | warning | Aging total differs from the receivable/payable control accounts |
| `fx_rate_mismatch` | warning | Base amount differs from tx × rate (skips imported history, realized-FX entries and settlement rows) |
| `open_item_inconsistent` | warning | Open amount exceeds the original amount, or has the opposite sign |
| `closed_period_posting` | warning | Ledger rows were created in a period after it closed |

Report-level checks use the same repository as the report pages, so when one
report's logic changes and the other's does not, the check catches it.
Row-level checks run on a tenant-scoped connection, one company at a time.

Install on a host:

```bash
install -m 0755 deploy/integrity/citus-integrity.sh /usr/local/sbin/citus-integrity.sh
install -m 0644 deploy/integrity/citus-integrity.{service,timer} /etc/systemd/system/
systemctl daemon-reload && systemctl enable --now citus-integrity.timer
```

## Layer 2: release drift gate

`Citus.ConsoleApp report-fingerprint [--company C000001] [--as-of yyyy-MM-dd]`
prints one line per report figure: Trial Balance, Balance Sheet, Profit and
Loss (all time, year to date, prior year, cash basis), A/R and A/P aging, and
Journal totals. It also prints order-independent hashes of the per-account
and per-item amounts. Two runs over the same data print identical text.

A release runs `release-gate.sh` while the services are stopped:

1. `snapshot <old consoleapp> <gate-dir> before <date>`
2. Swap in the new release.
3. `snapshot <new consoleapp> <gate-dir> after <date>`
4. `compare <gate-dir>`: if any figure changed, the deploy puts the old
   release back and fails. A release that is meant to change figures (a
   report fix) sets `ALLOW_REPORT_DRIFT=1` and `DRIFT_REASON="…"`, and the
   diff is kept in the backup folder.

The first release that ships the fingerprint command has no "before"
snapshot, so it only records a baseline.

## Layer 3: golden-dataset regression

`golden/golden-company.sql` is one fixed company, `CGOLD01` (base CAD, USD
enabled), with activity in 2025 and 2026 that touches every report: invoices
and customer payments, a credit note and its application, bills and bill
payments, expenses, a USD invoice paid at a different rate (realized FX), a
period-end revaluation (unrealized FX), a voided manual journal, a reversed
invoice and a reversed bill, and an invoice dated after the test dates.

`golden-check.sh <consoleapp-dir>` runs on the server as root:

1. Creates a throwaway database `citus_golden_check` from the production
   schema (schema only, plus the currency list; no production rows).
2. Loads the golden company.
3. Runs `report-fingerprint --expand` as of 2026-03-31 and 2026-06-30, and
   `integrity-check` as of 2026-06-30. `--expand` writes every account and
   open item on its own line instead of a hash.
4. Compares the output with `golden/expected.txt` and drops the database.

It exits 0 when the output matches, 5 when any line differs (the differing
lines are printed), and 1 on a setup failure. The deploy runs it with the new
build before the services stop, and stops the deploy if it does not pass.

Layer 2 asks "did this release change figures on real data?". Layer 3 asks
"are the figures right?": every figure in `expected.txt` was checked by hand.

| As of 2026-06-30 | Figure | How |
|---|---|---|
| Trial balance | 70,146.00 each side | bank 57,570.00 + USD 1,120.00 + A/R 3,656.00 + COGS 1,370.00 + rent 6,000.00 + office 430.00 |
| Balance sheet | assets 62,346.00 = liabilities 3,870.00 + equity 58,476.00 | equity = capital 50,000.00 + earnings to date 8,476.00 |
| P&L 2026 YTD | net income 1,726.00 | revenue 6,276.00 − COGS 1,370.00 − expenses 3,180.00 |
| P&L 2025 | net income 6,750.00 | revenue 10,000.00 − rent 3,000.00 − office 250.00 |
| Cash basis 2026 YTD | net income 1,476.00 | paid share of INV-1002 1,080.00 and INV-1003 1,500.00, FX 76.00, minus paid rent 1,000.00 and office 180.00 |
| A/P aging | 3,370.00 | BILL-2002 2,000.00 (1–30), BILL-2003 USD 1,000.00 = 1,370.00 (current); reversed BILL-2004 excluded |
| A/R aging | 3,656.00 | INV-1002 USD 1,200.00 = 1,656.00 after revaluation (> 90), INV-1003 2,000.00 (61–90); reversed INV-1004 excluded |
| Journal | 22 entries, 46 lines, 96,456.00 | entries dated on or before the as-of date |

When a change is meant to move a golden figure, run
`golden-check.sh <consoleapp-dir> --print`, check each changed line by hand,
and commit the new `expected.txt` with the code change.
