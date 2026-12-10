-- Preserve the source identity of historical journals so later business-document
-- migration can attach to these postings instead of posting them a second time.
alter table journal_entries add column if not exists import_reference_number text;
alter table journal_entry_lines add column if not exists import_party_name text;

-- Report readers join ledger rows back to their journal lines. Without this
-- index a tenant-filtered plan can scan the whole ledger once per source line.
create index if not exists ix_ledger_entries_company_journal_line
  on ledger_entries(company_id, journal_entry_line_id);

-- A foreign-currency cent can round to zero in the home currency. Keep that
-- legitimate line; an entirely zero line still does not belong in the ledger.
alter table journal_entry_lines drop constraint if exists journal_entry_lines_one_sided_base_chk;
alter table journal_entry_lines add constraint journal_entry_lines_one_sided_base_chk check (
  (debit > 0 and credit = 0) or (credit > 0 and debit = 0)
  or (debit = 0 and credit = 0 and
      ((tx_debit > 0 and tx_credit = 0) or (tx_credit > 0 and tx_debit = 0)))
);
alter table ledger_entries drop constraint if exists ledger_entries_one_sided_base_chk;
alter table ledger_entries add constraint ledger_entries_one_sided_base_chk check (
  (debit > 0 and credit = 0) or (credit > 0 and debit = 0)
  or (debit = 0 and credit = 0 and
      ((tx_debit > 0 and tx_credit = 0) or (tx_credit > 0 and tx_debit = 0)))
);

create table if not exists quickbooks_journal_import_batches (
  id uuid primary key,
  company_id char(7) not null references companies(id),
  source_manifest jsonb not null,
  previous_configuration jsonb not null,
  verification jsonb not null,
  created_by_user_id char(7) not null references users(id),
  created_at timestamptz not null default now(),
  unique (company_id, id)
);
create table if not exists quickbooks_journal_import_accounts (
  company_id char(7) not null references companies(id),
  source_key text not null,
  batch_id uuid not null references quickbooks_journal_import_batches(id),
  account_id uuid not null references accounts(id),
  source_code text,
  source_full_name text not null,
  source_record jsonb not null,
  primary key (company_id, source_key)
);
create table if not exists quickbooks_journal_import_documents (
  company_id char(7) not null references companies(id),
  source_transaction_id text not null,
  batch_id uuid not null references quickbooks_journal_import_batches(id),
  source_id uuid not null,
  journal_entry_id uuid not null references journal_entries(id),
  source_transaction_type text not null,
  source_number text,
  source_party_name text,
  posting_date date not null,
  currency_code char(3) not null references currency_catalog(code),
  source_fingerprint text not null,
  source_rows jsonb not null,
  migration_state text not null default 'posted_gl_only',
  primary key (company_id, source_transaction_id),
  unique (company_id, journal_entry_id)
);

do $import_rls$
declare t text;
begin
  foreach t in array array[
    'quickbooks_journal_import_batches',
    'quickbooks_journal_import_accounts',
    'quickbooks_journal_import_documents'
  ] loop
    execute format('alter table %I enable row level security', t);
    execute format('alter table %I force row level security', t);
    execute format('drop policy if exists tenant_isolation on %I', t);
    execute format('create policy tenant_isolation on %I to citus_app using '
      || '(current_setting(''app.bypass_company_filter'',true) = ''true'' '
      || 'or company_id::text = current_setting(''app.company_id'',true))', t);
    execute format('grant select,insert,update,delete on %I to citus_app', t);
  end loop;
end
$import_rls$;
