-- Per-company date display format. Drives the central date formatter so a
-- company can choose between "yyyymmdd" (e.g. 2026/12/09) and "mmddyyyy"
-- (e.g. 12/09/2026). not-null default 'yyyymmdd' => every existing row
-- backfills to the ISO-style default, matching the historic "yyyy-MM-dd"
-- hardcoded format. The accounting API also adds this column on startup via
-- EnsureSchemaAsync; this migration keeps the formal deploy path in sync.
alter table companies add column if not exists date_format text not null default 'yyyymmdd';

alter table companies drop constraint if exists companies_date_format_chk;
alter table companies add constraint companies_date_format_chk
  check (date_format in ('yyyymmdd', 'mmddyyyy'));
