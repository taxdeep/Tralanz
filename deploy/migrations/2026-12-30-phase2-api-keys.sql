-- Tralanz Phase 2 (P2.3): company-scoped API keys for the versioned /api/v1 surface.
-- Additive-only: creates one new platform table plus its own indexes and RLS
-- policy. No existing table, column or constraint is touched.
-- Idempotent: safe to apply repeatedly (create if not exists, drop + create policy).
--
-- Rollback:
--   drop table if exists platform_api_keys;

create table if not exists platform_api_keys (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  name text not null,
  key_prefix text not null,
  key_hash text not null unique,
  scopes text[] not null default '{}'::text[],
  created_by_user_id char(7) null references users(id) on delete set null,
  created_at timestamptz not null default now(),
  last_used_at timestamptz null,
  expires_at timestamptz null,
  revoked_at timestamptz null,
  revoked_by_user_id char(7) null references users(id) on delete set null,
  constraint platform_api_keys_name_not_blank_chk check (length(btrim(name)) > 0)
);

create index if not exists ix_platform_api_keys_company
  on platform_api_keys (company_id, created_at desc);

do $api_keys_rls$
begin
  if exists (select 1 from pg_roles where rolname = 'citus_app') then
    execute 'alter table platform_api_keys enable row level security';
    execute 'alter table platform_api_keys force row level security';
    execute 'drop policy if exists tenant_isolation on platform_api_keys';
    execute '
      create policy tenant_isolation on platform_api_keys to citus_app
      using (current_setting(''app.bypass_company_filter'', true) = ''true''
             or company_id::text = current_setting(''app.company_id'', true))';
    execute 'grant select, insert, update, delete on platform_api_keys to citus_app';
  end if;
end
$api_keys_rls$;
