-- 2026-12-28: Company-scoped manual journal-entry line templates (Phase 1 quick entry).
--
-- Why: Phase 1 adds "save as template / apply template" to the manual journal
-- entry form. A template stores only a line blueprint (account id + display
-- snapshot, direction, optional fixed amount, description); applying a
-- template creates a NEW draft in the open period and never posts, never
-- mutates the template, and never auto-balances.
--
-- D7 (additive only): this file ONLY creates a new table + its own indexes.
-- No existing table, column or constraint is altered. The table is not an
-- accounting truth source: account ids are references and amounts are
-- optional suggestions only.
--
-- Idempotent: every statement is "if not exists" / guarded; the RLS policy is
-- dropped and recreated. The RLS block is guarded on the citus_app role so
-- developer/test databases without that role still apply the table cleanly
-- (the sync-test-db runner soft-fails otherwise).
--
-- Rollback: drop table if exists journal_entry_templates; (nothing else
-- depends on this table).

create table if not exists journal_entry_templates (
  id                 uuid primary key default gen_random_uuid(),
  company_id         char(7) not null references companies(id) on delete cascade,
  name               text not null,
  description        text null,
  lines              jsonb not null default '[]'::jsonb,
  is_active          boolean not null default true,
  created_at         timestamptz not null default now(),
  created_by_user_id char(7) null references users(id) on delete set null,
  updated_at         timestamptz not null default now(),
  updated_by_user_id char(7) null references users(id) on delete set null,
  constraint journal_entry_templates_name_not_blank_chk check (length(btrim(name)) > 0),
  constraint journal_entry_templates_lines_array_chk check (jsonb_typeof(lines) = 'array')
);

-- Template names are unique per company, case/space-insensitively.
create unique index if not exists ux_journal_entry_templates_company_name
  on journal_entry_templates (company_id, lower(btrim(name)));

-- Listing templates for the picker / maintenance page is by company + active flag.
create index if not exists ix_journal_entry_templates_company_active
  on journal_entry_templates (company_id, is_active, updated_at desc);

do $templates_rls$
begin
  if exists (select 1 from pg_roles where rolname = 'citus_app') then
    execute 'alter table journal_entry_templates enable row level security';
    execute 'alter table journal_entry_templates force row level security';
    execute 'drop policy if exists tenant_isolation on journal_entry_templates';
    execute '
      create policy tenant_isolation on journal_entry_templates to citus_app
      using (current_setting(''app.bypass_company_filter'', true) = ''true''
             or company_id::text = current_setting(''app.company_id'', true))';
    execute 'grant select, insert, update, delete on journal_entry_templates to citus_app';
  end if;
end
$templates_rls$;
