-- 2026-12-12: Enforce journal_entries.base_currency_code == company base.
--
-- A2 (from the FX/Journal architecture audit): journal_entries carries
-- both a transaction_currency_code and a base_currency_code. The base
-- currency of a journal entry MUST equal the company's functional (base)
-- currency — every base-currency amount in a posted JE is denominated in
-- the company base currency, so a JE whose base_currency_code disagrees
-- with the company base is a data corruption that silently makes the
-- entry report in the wrong currency.
--
-- History: manual journal entries were once persisted with
-- base_currency_code = the transaction currency (e.g. a USD JE on a
-- CAD-base company stored base_currency_code = 'USD'), which then flowed
-- into downstream reports as if it were CAD. The code was fixed to write
-- the company base, but no DB-level guard prevents a future regression.
--
-- A CHECK constraint cannot reference another table (companies), so this
-- is implemented as a BEFORE INSERT OR UPDATE trigger that compares the
-- row's base_currency_code against the owning company's
-- base_currency_code.
--
-- Idempotent: drop trigger if exists + create or replace function.
-- Verified at write time that no existing row violates the invariant
-- (0 mismatches in production), so the trigger cannot block legit data.

create or replace function journal_entry_base_currency_guard()
returns trigger as $$
declare
  company_base_currency char(3);
begin
  if new.company_id is null then
    return new;
  end if;

  select c.base_currency_code
    into company_base_currency
    from companies c
   where c.id = new.company_id;

  if company_base_currency is null then
    return new;
  end if;

  if new.base_currency_code is distinct from company_base_currency then
    raise exception
      'journal_entry % base_currency_code % does not match company % base currency %',
      new.display_number, new.base_currency_code, new.company_id, company_base_currency
      using errcode = 'check_violation';
  end if;

  return new;
end;
$$ language plpgsql;

drop trigger if exists trg_journal_entry_base_currency on journal_entries;
create trigger trg_journal_entry_base_currency
  before insert or update of base_currency_code, company_id on journal_entries
  for each row
  execute function journal_entry_base_currency_guard();
