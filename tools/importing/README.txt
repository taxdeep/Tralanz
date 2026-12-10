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
