-- Tralanz Phase 2 (P2.5): staged CSV imports (batches + per-row staging).
-- Additive-only: creates two new platform tables plus their own indexes and RLS
-- policies. No existing table, column or constraint is touched.
-- Idempotent: safe to apply repeatedly (create if not exists, drop + create policy).
--
-- Rollback (reverse dependency order):
--   drop table if exists platform_import_rows;
--   drop table if exists platform_import_batches;

create table if not exists platform_import_batches (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  kind text not null,
  status text not null default 'uploaded',
  file_name text not null default '',
  row_count int not null default 0,
  valid_count int not null default 0,
  invalid_count int not null default 0,
  imported_count int not null default 0,
  skipped_count int not null default 0,
  mapping jsonb not null default '{}'::jsonb,
  summary jsonb not null default '{}'::jsonb,
  job_id uuid null references platform_jobs(id) on delete set null,
  created_by_user_id char(7) null references users(id) on delete set null,
  created_at timestamptz not null default now(),
  validated_at timestamptz null,
  completed_at timestamptz null,
  constraint platform_import_batches_status_chk
    check (status in ('uploaded','validated','committing','completed','failed','cancelled')),
  constraint platform_import_batches_counts_chk
    check (row_count >= 0 and valid_count >= 0 and invalid_count >= 0
           and imported_count >= 0 and skipped_count >= 0),
  constraint platform_import_batches_kind_not_blank_chk check (length(btrim(kind)) > 0)
);

create index if not exists ix_platform_import_batches_company
  on platform_import_batches (company_id, created_at desc);

create table if not exists platform_import_rows (
  id bigserial primary key,
  batch_id uuid not null references platform_import_batches(id) on delete cascade,
  company_id char(7) not null,
  row_number int not null,
  raw jsonb not null default '{}'::jsonb,
  normalized jsonb not null default '{}'::jsonb,
  status text not null default 'pending',
  errors jsonb not null default '[]'::jsonb,
  constraint platform_import_rows_status_chk
    check (status in ('pending','valid','invalid','imported','skipped')),
  constraint ux_platform_import_rows_batch_row unique (batch_id, row_number),
  constraint platform_import_rows_row_number_chk check (row_number > 0)
);

create index if not exists ix_platform_import_rows_batch_status
  on platform_import_rows (batch_id, status, row_number);

create index if not exists ix_platform_import_rows_company
  on platform_import_rows (company_id, batch_id);

do $imports_rls$
declare
  tbl text;
begin
  if exists (select 1 from pg_roles where rolname = 'citus_app') then
    foreach tbl in array array[
      'platform_import_batches',
      'platform_import_rows'
    ]
    loop
      execute format('alter table %I enable row level security', tbl);
      execute format('alter table %I force row level security', tbl);
      execute format('drop policy if exists tenant_isolation on %I', tbl);
      execute format(
        'create policy tenant_isolation on %I to citus_app '
        || 'using (current_setting(''app.bypass_company_filter'', true) = ''true'' '
        || 'or company_id::text = current_setting(''app.company_id'', true))',
        tbl);
      execute format('grant select, insert, update, delete on %I to citus_app', tbl);
    end loop;
    execute 'grant usage, select on sequence platform_import_rows_id_seq to citus_app';
  end if;
end
$imports_rls$;
