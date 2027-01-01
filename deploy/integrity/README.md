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
