-- 2026-12-28: Read-path indexes for Phase 1 server-side list paging (D7 additive only).
--
-- Scope: additive indexes on existing read-path tables only. No existing
-- table, column, constraint or data is altered.
--
-- Verified on an isolated clone of the production schema (177 tables, 135 RLS
-- policies) with synthetic rows (company A: 5,000 invoices / 5,000 bills /
-- 10,000 journal entries / 20,000 journal entry lines; company B: 3,000 /
-- 3,000 / 6,000 / 12,000). EXPLAIN (ANALYZE, BUFFERS) outcome, 2026-12-28:
--
--   1. The real list queries order by created_at as the tiebreak, not by id:
--        invoices: order by invoice_date desc, created_at desc limit 200
--                  (PostgresInvoiceDocumentRepository.cs:300/312)
--        bills:    order by bill_date desc, created_at desc
--                  (PostgreSqlBillStore.cs:100)
--      An earlier draft used (date desc, id desc). Measured: with id the plan
--      still needed an Incremental Sort (0.85 ms for LIMIT 200), while the
--      created_at-aligned index produces an ordered Index Scan with no Sort
--      (0.35 ms for invoices, 0.36 ms for bills LIMIT 200).
--
--   2. A candidate expression index for journal_entries
--        (company_id, (coalesce(posted_at, created_at)) desc, display_number desc)
--      was NOT usable: the review list aggregates with GROUP BY before
--      ORDER BY / LIMIT (PostgresJournalEntryReviewRepository.cs:33-83), so even
--      with enable_seqscan=off the planner chose HashAggregate + top-N Sort and
--      never touched the index. Removed from this migration (do not add it
--      unless the query shape changes).
--
--   3. Note on RLS: with the application session role (citus_app, app.company_id
--      set), the tenant policy's current_setting(...) predicate makes the
--      planner estimate only ~50 rows for a 5,000-row company, so at this data
--      size it still picks Seq Scan + Sort. This affects existing indexes too
--      and is not specific to these definitions. Without that misestimate the
--      two indexes below are chosen and remove the sort; re-evaluate with
--      production-scale data when P1.5 server-side paging lands.
--
-- What already exists in the baseline schema and is NOT duplicated here:
--   accounts       (company_id, root_type, code)        -> idx_accounts_company_root_code
--   customers      (company_id, display_name)           -> idx_customers_company_name
--   vendors        (company_id, display_name)           -> idx_vendors_company_name
--   invoices       (company_id, status, invoice_date desc) -> idx_invoices_company_status_date
--   bills          (company_id, status, bill_date desc)    -> idx_bills_company_status_date
--   journal_entries (company_id, source_type, source_id)   -> idx_journal_entries_company_source
--
-- Idempotent: create index if not exists.
-- Rollback: drop index if exists ix_invoices_company_date_created;
--           drop index if exists ix_bills_company_date_created;

create index if not exists ix_invoices_company_date_created
  on invoices (company_id, invoice_date desc, created_at desc);

create index if not exists ix_bills_company_date_created
  on bills (company_id, bill_date desc, created_at desc);
