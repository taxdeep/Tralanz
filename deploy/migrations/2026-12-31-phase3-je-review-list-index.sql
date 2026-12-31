-- 2026-12-31: Covering index for the journal-entry review list read path (D7 additive only).
--
-- Scope: one additive index on ledger_entries. No existing table, column,
-- constraint or data is altered.
--
-- Context: PostgresJournalEntryReviewRepository.ListRecentPageAsync resolves
-- each listed entry's date with a correlated lookup
--   (select le.posting_date from ledger_entries le
--     where le.company_id = ? and le.journal_entry_id = ? limit 1)
-- With no journal_entry_id-prefixed index on ledger_entries, the planner scans
-- the whole table once per output row. Measured on an isolated clone of the
-- production schema (2026-12-31; 23,089 ledger rows / 8,516 journal entries
-- for one company; citus_app session with app.company_id set): 4.3-5.5 ms per
-- execution, review list p95 460 ms for page 1 and 17.3 s at OFFSET 4000.
--
-- (company_id, journal_entry_id) INCLUDE (posting_date) answers each lookup
-- with one index-only probe. Paired with the page-first SQL rewrite in
-- ListRecentPageAsync (line count and entry date resolved only for the page
-- rows), the review list is brought back toward the 100 ms p95 target.
--
-- Idempotent: create index if not exists.
-- Rollback: drop index if exists ix_ledger_entries_company_journal_entry;

create index if not exists ix_ledger_entries_company_journal_entry
  on ledger_entries (company_id, journal_entry_id)
  include (posting_date);
