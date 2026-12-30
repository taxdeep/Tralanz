-- Tralanz Phase 2 (P2.4): company-scoped webhook subscriptions, outbox events
-- and delivery ledger. Additive-only: creates three new platform tables plus
-- their own indexes and RLS policies. No existing table, column or constraint
-- is touched. Idempotent: safe to apply repeatedly (create if not exists,
-- drop + create policy).
--
-- Rollback (reverse dependency order):
--   drop table if exists platform_webhook_deliveries;
--   drop table if exists platform_outbox_events;
--   drop table if exists platform_webhook_subscriptions;

create table if not exists platform_webhook_subscriptions (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  name text not null,
  target_url text not null,
  event_types text[] not null default '{}'::text[],
  secret_encrypted text not null,
  is_active boolean not null default true,
  description text not null default '',
  created_at timestamptz not null default now(),
  created_by_user_id char(7) null references users(id) on delete set null,
  updated_at timestamptz not null default now(),
  updated_by_user_id char(7) null references users(id) on delete set null,
  constraint platform_webhook_subscriptions_url_chk check (target_url ~ '^https?://'),
  constraint platform_webhook_subscriptions_events_chk check (cardinality(event_types) > 0),
  constraint platform_webhook_subscriptions_name_not_blank_chk check (length(btrim(name)) > 0),
  constraint platform_webhook_subscriptions_secret_not_blank_chk check (length(btrim(secret_encrypted)) > 0)
);

create unique index if not exists ux_platform_webhook_subscriptions_name
  on platform_webhook_subscriptions (company_id, lower(btrim(name)));

create index if not exists ix_platform_webhook_subscriptions_active
  on platform_webhook_subscriptions (company_id, is_active);

create table if not exists platform_outbox_events (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  event_type text not null,
  payload jsonb not null default '{}'::jsonb,
  occurred_at timestamptz not null default now(),
  created_at timestamptz not null default now()
);

create index if not exists ix_platform_outbox_events_company_type
  on platform_outbox_events (company_id, event_type, occurred_at desc);

create table if not exists platform_webhook_deliveries (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  subscription_id uuid not null references platform_webhook_subscriptions(id) on delete cascade,
  event_id uuid not null references platform_outbox_events(id) on delete cascade,
  event_type text not null,
  status text not null default 'pending',
  attempts int not null default 0,
  next_attempt_at timestamptz not null default now(),
  last_status_code int null,
  last_error text null,
  response_excerpt text null,
  created_at timestamptz not null default now(),
  completed_at timestamptz null,
  constraint platform_webhook_deliveries_status_chk
    check (status in ('pending','succeeded','failed','dead_letter')),
  constraint ux_platform_webhook_deliveries_sub_event unique (subscription_id, event_id),
  constraint platform_webhook_deliveries_attempts_chk check (attempts >= 0)
);

create index if not exists ix_platform_webhook_deliveries_due
  on platform_webhook_deliveries (status, next_attempt_at)
  where status in ('pending','failed');

create index if not exists ix_platform_webhook_deliveries_subscription
  on platform_webhook_deliveries (company_id, subscription_id, created_at desc);

do $webhooks_rls$
declare
  tbl text;
begin
  if exists (select 1 from pg_roles where rolname = 'citus_app') then
    foreach tbl in array array[
      'platform_webhook_subscriptions',
      'platform_outbox_events',
      'platform_webhook_deliveries'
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
  end if;
end
$webhooks_rls$;
