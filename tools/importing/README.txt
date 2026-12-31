QuickBooks historical Journal import

This tool restores an exported Journal into journal_entries,
journal_entry_lines and ledger_entries. It does not create invoices, bills,
payments or payment applications. Original transaction IDs, reference numbers,
party names and all CSV posting rows are retained for a later document phase.
That phase must attach documents to the existing journal IDs rather than post
the same financial event again.

Prerequisites
  - A verified PostgreSQL backup and an empty target general ledger.
  - An explicitly reviewed target company, owner and CAD base currency.
  - The 38-column Journal export containing Foreign debit/Foreign credit,
    and the Account List export. This parser checks their column positions.
  - Python 3 with psycopg 3 on the database host; run as the PostgreSQL OS
    administrator using peer authentication. Keep source files and output
    outside the repository with restricted filesystem permissions.

Run the same command first without --commit; it rolls back the entire import,
including schema and configuration changes. Review its verification output,
then add --commit. Repeating a committed batch is a no-op; other existing
journals cause the tool to stop rather than merge an unreviewed ledger.

  python3 quickbooks_journal_import.py \
    --journal '/private/path/Journal.csv' \
    --accounts '/private/path/Account List.csv' \
    --company C000001 --expected-company '<exact legal name>' \
    --actor U000001 --database citus_accounting \
    --migration deploy/migrations/2026-12-06-quickbooks-journal-import.sql \
    --output '/private/path/result.json'

The importer preserves source CAD postings and native amounts independently.
It never regenerates CAD postings using the rounded exchange rate in the CSV.
When a precise original rate is unavailable, the header rate is derived from
posted amounts and its source explicitly identifies that derivation. The
reported rounded rate remains in the retained CSV fields.

All-zero information rows remain in source provenance. Zero journals retain
their headers; journal reports based on financial lines therefore omit them.
A nonzero native amount rounded to zero CAD remains a financial line.

Source account codes must be six digits. Uncoded source accounts receive
980001 upwards. Unused template accounts move to 990001 upwards, preserving
their IDs and platform mappings; ordinary unused templates become inactive.
Mapped control accounts reuse the original platform IDs. Historical deleted
accounts and missing parents are recovered from complete source account names.
The previous chart/configuration is retained in the import batch audit data.

Verification includes per-journal balance in both currencies, every account's
native/base debit/credit turnover, reported source account balances, row counts,
and a source-file hash manifest. Schema changes include tenant-isolated source
provenance tables and the index needed by full journal reports.

Parser checks:
  python -m unittest discover -s tools/importing -v


Wave Accounting historical ledger import

wave_ledger_import.py restores a Wave "Accounting" export (transactions,
customers, vendors, bill items) into journal_entries, journal_entry_lines and
ledger_entries, plus customer/vendor master records. Like the QuickBooks tool
it creates no bills, invoices or payments: those events are already inside the
exported ledger and must later be attached to the existing journal IDs. The
bill-items file is parsed and hashed as source provenance and cross-checked
against the bills posted in the ledger, not posted again.

Prerequisites
  - A verified backup and a target company with an empty ledger and no
    customers, vendors, invoices or bills. A non-empty company is refused
    unless it already holds exactly this batch.
  - Python 3 with psycopg 3 on the database host, run as the PostgreSQL OS
    administrator (peer authentication); keep the source files and output
    outside the repository with restricted permissions.
  - The source export's currency. Wave postings carry no second currency
    column, so transaction currency equals base currency and exchange_rate = 1.
    When the company is still on an empty default currency that differs from
    the export currency, --switch-base-currency-from moves the company, its
    primary book, chart accounts, chart-template binding, enabled currency and
    settings to the export currency in the same transaction, recording the
    previous configuration in audit_logs (base_currency_changed).

Run first without --commit: the whole transaction, including the currency
switch, is rolled back and the verification block is printed. Add --commit to
write. Re-running the same manifest is a no-op (already_imported) keyed by the
source hashes; a different manifest on a non-empty company is refused.

  python3 wave_ledger_import.py \
    --journal '/private/path/accounting.csv' \
    --customers '/private/path/customers.csv' \
    --vendors '/private/path/vendors.csv' \
    --bills '/private/path/bill_items.csv' \
    --company C000003 --expected-company '<exact legal name>' \
    --actor U000001 --database citus_accounting \
    --switch-base-currency-from CAD \
    --output '/private/path/result.json'

The Wave account-name to chart-code map (ACCOUNT_TARGETS / NEW_ACCOUNTS) is
specific to the reviewed export; extend it only after reviewing the source
account list. Every Wave account must map to an existing active account or to
a new template account declared in NEW_ACCOUNTS.

Zero-amount journals keep their headers with no lines and zero-amount source
lines stay in the source provenance but are not posted. Each journal is
written with display_number WAVE-<transaction id>, source_type wave_<kind>,
posting_run_id = batch id, idempotency key and import_reference_number =
transaction id. Verification checks source versus posted totals, per-journal
and per-account balance, ledger trial balance, counts, and the file hashes.
