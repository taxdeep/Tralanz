-- Tralanz Phase 2 (P2.2): persistent job center.
-- Additive-only: creates two new platform tables plus their own indexes and RLS
-- policies. No existing table, column or constraint is touched.
-- Idempotent: safe to apply repeatedly (create if not exists, drop + create policy).
--
-- Rollback:
--   drop table if exists platform_job_events;
--   drop table if exists platform_jobs;

create table if not exists platform_jobs (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) null references companies(id) on delete cascade,
  job_type text not null,
  display_name text not null default '',
  status text not null default 'queued',
  progress smallint not null default 0,
  payload jsonb not null default '{}'::jsonb,
  result jsonb null,
  error_message text null,
  attempts int not null default 0,
  max_attempts int not null default 3,
  idempotency_key text null,
  priority int not null default 100,
  available_at timestamptz not null default now(),
  cancel_requested boolean not null default false,
  lease_expires_at timestamptz null,
  created_by_user_id char(7) null references users(id) on delete set null,
  created_at timestamptz not null default now(),
  started_at timestamptz null,
  completed_at timestamptz null,
  constraint platform_jobs_status_chk
    check (status in ('queued','running','succeeded','failed','cancelled')),
  constraint platform_jobs_progress_chk check (progress between 0 and 100)
);

-- Idempotency: at most one job per company + type + caller-supplied key.
create unique index if not exists ux_platform_jobs_idempotency
  on platform_jobs (company_id, job_type, idempotency_key)
  where idempotency_key is not null;

-- Worker claim path: queued jobs ordered by priority then creation time.
create index if not exists ix_platform_jobs_claim
  on platform_jobs (status, priority, available_at, created_at)
  where status = 'queued';

-- Company-scoped job history listing.
create index if not exists ix_platform_jobs_company_created
  on platform_jobs (company_id, created_at desc);

create table if not exists platform_job_events (
  id bigserial primary key,
  job_id uuid not null references platform_jobs(id) on delete cascade,
  company_id char(7) null,
  level text not null default 'info',
  message text not null,
  data jsonb not null default '{}'::jsonb,
  created_at timestamptz not null default now()
);

create index if not exists ix_platform_job_events_job
  on platform_job_events (job_id, id);

do $job_center_rls$
begin
  if exists (select 1 from pg_roles where rolname = 'citus_app') then
    execute 'alter table platform_jobs enable row level security';
    execute 'alter table platform_jobs force row level security';
    execute 'drop policy if exists tenant_isolation on platform_jobs';
    execute '
      create policy tenant_isolation on platform_jobs to citus_app
      using (current_setting(''app.bypass_company_filter'', true) = ''true''
             or company_id::text = current_setting(''app.company_id'', true))';
    execute 'grant select, insert, update, delete on platform_jobs to citus_app';

    execute 'alter table platform_job_events enable row level security';
    execute 'alter table platform_job_events force row level security';
    execute 'drop policy if exists tenant_isolation on platform_job_events';
    execute '
      create policy tenant_isolation on platform_job_events to citus_app
      using (current_setting(''app.bypass_company_filter'', true) = ''true''
             or company_id::text = current_setting(''app.company_id'', true))';
    execute 'grant select, insert, update, delete on platform_job_events to citus_app';
    execute 'grant usage, select on sequence platform_job_events_id_seq to citus_app';
  end if;
end
$job_center_rls$;
