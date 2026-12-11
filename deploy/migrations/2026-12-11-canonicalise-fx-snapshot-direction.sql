-- 2026-12-11: Canonicalise company_fx_rate_snapshots direction to
-- base=company base currency, quote=transaction currency.
--
-- Background: the posting engine (DefaultPostingEngine ->
-- LocalFirstFxResolutionService -> PostgresFxSnapshotRepository) expects
-- the rate stored as tx_to_base with base_currency_code = company base
-- and quote_currency_code = transaction currency (the same convention as
-- fx_rates_daily.value_basis = 'tx_to_base' and the
-- EnsureJournalInvariants check in DefaultPostingSupport).
--
-- Legacy manual-JE snapshots were written with the pair inverted
-- (base = transaction currency, quote = company base). Their RATE value
-- is already tx_to_base (verified row-by-row against fx_rates_daily:
-- e.g. base=USD/quote=CAD/rate=1.3854 == fx_rates_daily
-- base=CAD/quote=USD/rate=1.3854 tx_to_base). So only the LABELS need
-- swapping; the rate column is left untouched.
--
-- Idempotent: the UPDATE predicate only matches rows whose
-- base_currency_code differs from the company's base currency. Once a row
-- has been corrected, its base_currency_code == company base, so it no
-- longer matches and a re-run is a no-op.
--
-- Verified against production data at write time: 4 manual rows existed
-- (all base=USD, quote=CAD on a CAD-base company); none were already
-- canonical.
update company_fx_rate_snapshots s
   set base_currency_code = s.quote_currency_code,
       quote_currency_code = s.base_currency_code
  from companies c
 where s.company_id = c.id
   and c.base_currency_code is not null
   and s.base_currency_code <> c.base_currency_code;
