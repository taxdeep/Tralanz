-- 2026-12-30: Company-scoped custom field definitions and side-car values (Phase 2 / P2.1).
--
-- Why: P2.1 adds operator-defined fields on a small, explicit whitelist of
-- master-data entities (customers, vendors) without touching any core table.
-- Definitions live per company; values live in a side-car keyed by
-- (company_id, entity_name, entity_id) so a definition can be deactivated,
-- re-enabled, or deleted (when unused) without altering the entity table.
--
-- D7 (additive only): this file ONLY creates two new tables plus their own
-- indexes. No existing table, column, constraint or row is altered. Neither
-- table is an accounting truth source: journal_entries / ledger_entries /
-- open items / accounts / tax codes / identity tables are never extendable.
--
-- Idempotent: every statement is "if not exists" / guarded; the RLS policies
-- are dropped and recreated. The RLS block is guarded on the citus_app role so
-- developer/test databases without that role still apply the tables cleanly.
--
-- Rollback:
--   drop table if exists custom_field_values;
--   drop table if exists custom_field_definitions;

create table if not exists custom_field_definitions (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  entity_name text not null,
  field_key text not null,
  label text not null,
  field_type text not null,
  options jsonb not null default '[]'::jsonb,
  validation jsonb not null default '{}'::jsonb,
  read_permission text null,
  write_permission text null,
  display_order int not null default 0,
  is_active boolean not null default true,
  created_at timestamptz not null default now(),
  created_by_user_id char(7) null references users(id) on delete set null,
  updated_at timestamptz not null default now(),
  updated_by_user_id char(7) null references users(id) on delete set null,
  constraint custom_field_definitions_type_chk
    check (field_type in ('text','textarea','number','decimal','date','boolean','select')),
  constraint custom_field_definitions_key_chk
    check (field_key ~ '^[a-z][a-z0-9_]{0,39}$')
);

-- Field keys are unique per company + entity, case-insensitively.
create unique index if not exists ux_custom_field_definitions_key
  on custom_field_definitions (company_id, entity_name, lower(field_key));

-- Listing definitions for one entity is by company + entity + active + order.
create index if not exists ix_custom_field_definitions_lookup
  on custom_field_definitions (company_id, entity_name, is_active, display_order);

create table if not exists custom_field_values (
  company_id char(7) not null references companies(id) on delete cascade,
  entity_name text not null,
  entity_id uuid not null,
  values jsonb not null default '{}'::jsonb,
  updated_at timestamptz not null default now(),
  updated_by_user_id char(7) null references users(id) on delete set null,
  primary key (company_id, entity_name, entity_id)
);

do $custom_fields_rls$
begin
  if exists (select 1 from pg_roles where rolname = 'citus_app') then
    execute 'alter table custom_field_definitions enable row level security';
    execute 'alter table custom_field_definitions force row level security';
    execute 'drop policy if exists tenant_isolation on custom_field_definitions';
    execute '
      create policy tenant_isolation on custom_field_definitions to citus_app
      using (current_setting(''app.bypass_company_filter'', true) = ''true''
             or company_id::text = current_setting(''app.company_id'', true))';
    execute 'grant select, insert, update, delete on custom_field_definitions to citus_app';

    execute 'alter table custom_field_values enable row level security';
    execute 'alter table custom_field_values force row level security';
    execute 'drop policy if exists tenant_isolation on custom_field_values';
    execute '
      create policy tenant_isolation on custom_field_values to citus_app
      using (current_setting(''app.bypass_company_filter'', true) = ''true''
             or company_id::text = current_setting(''app.company_id'', true))';
    execute 'grant select, insert, update, delete on custom_field_values to citus_app';
  end if;
end
$custom_fields_rls$;
