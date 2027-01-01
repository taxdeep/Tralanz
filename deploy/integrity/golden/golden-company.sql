-- Golden dataset for report regression (anti-drift layer 3).
--
-- One fixed company, CGOLD01 (base CAD, USD enabled), with two fiscal years
-- of activity that exercises every report: invoices, customer payments,
-- a credit note and its application, bills and bill payments, expenses,
-- a USD invoice settled at a different rate (realized FX), a period-end FX
-- revaluation (unrealized FX), a voided manual journal, a reversed invoice and bill,
-- and one entry dated after the test as-of dates.
--
-- The rows mirror what the posting code writes (journal entry, lines and
-- ledger rows; open items and settlement applications for AR/AP). Load it
-- as a superuser into an empty copy of the production schema; golden-check.sh
-- does this and compares the report output with expected.txt.
--
-- Hand-computed answers at 2026-06-30 (see README.md for the full table):
--   TB totals 70,146.00 each side; assets 62,346.00; liabilities 3,870.00;
--   equity 58,476.00 (capital 50,000.00 + earnings to date 8,476.00);
--   P&L 2026 YTD net income 1,726.00; 2025 net income 6,750.00;
--   cash-basis 2026 YTD net income 1,476.00;
--   A/R open 3,656.00 (INV-1002 1,656.00 > 90 days, INV-1003 2,000.00 61-90);
--   A/P open 3,370.00 (BILL-2002 2,000.00 1-30 days, BILL-2003 1,370.00 current).

\set ON_ERROR_STOP on
begin;

insert into users (id, email, username, display_name, password_hash, status)
values ('UGOLD01', 'golden@example.invalid', 'golden', 'Golden Dataset', '!', 'active');

insert into companies (id, entity_number, legal_name, base_currency_code, multi_currency_enabled, status)
values ('CGOLD01', 'EN2026GOLD0', 'Golden Ledger Test Co', 'CAD', true, 'active');

insert into accounts (id, company_id, entity_number, code, name, root_type, detail_type, currency_code)
values
  ('a0000000-0000-4000-8000-000000000001', 'CGOLD01', 'EN2026GA001', '10100', 'Chequing',            'asset',         'bank',                'CAD'),
  ('a0000000-0000-4000-8000-000000000002', 'CGOLD01', 'EN2026GA002', '10200', 'US Dollar Account',   'asset',         'bank',                'USD'),
  ('a0000000-0000-4000-8000-000000000003', 'CGOLD01', 'EN2026GA003', '12000', 'Accounts Receivable', 'asset',         'accounts_receivable', null),
  ('a0000000-0000-4000-8000-000000000004', 'CGOLD01', 'EN2026GA004', '20000', 'Accounts Payable',    'liability',     'accounts_payable',    null),
  ('a0000000-0000-4000-8000-000000000005', 'CGOLD01', 'EN2026GA005', '23000', 'Sales Tax Payable',   'liability',     'tax',                 null),
  ('a0000000-0000-4000-8000-000000000006', 'CGOLD01', 'EN2026GA006', '30000', 'Share Capital',       'equity',        'capital_stock',       null),
  ('a0000000-0000-4000-8000-000000000007', 'CGOLD01', 'EN2026GA007', '40000', 'Service Revenue',     'revenue',       'service_revenue',     null),
  ('a0000000-0000-4000-8000-000000000008', 'CGOLD01', 'EN2026GA008', '48000', 'Exchange Gain/Loss',  'revenue',       'fx',                  null),
  ('a0000000-0000-4000-8000-000000000009', 'CGOLD01', 'EN2026GA009', '50000', 'Cost of Sales',       'cost_of_sales', 'cogs',                null),
  ('a0000000-0000-4000-8000-000000000010', 'CGOLD01', 'EN2026GA010', '60000', 'Rent',                'expense',       'rent',                null),
  ('a0000000-0000-4000-8000-000000000011', 'CGOLD01', 'EN2026GA011', '61000', 'Office Supplies',     'expense',       'office',              null),
  ('a0000000-0000-4000-8000-000000000012', 'CGOLD01', 'EN2026GA012', '69000', 'Unused Expense',      'expense',       'other_expense',       null);

insert into customers (id, company_id, entity_number, display_name, default_currency_code)
values
  ('c0000000-0000-4000-8000-000000000001', 'CGOLD01', 'EN2026GC001', 'Alpha Studio',   'CAD'),
  ('c0000000-0000-4000-8000-000000000002', 'CGOLD01', 'EN2026GC002', 'Beta Corp',      'USD'),
  ('c0000000-0000-4000-8000-000000000003', 'CGOLD01', 'EN2026GC003', 'Gamma Partners', 'CAD');

insert into vendors (id, company_id, entity_number, display_name, default_currency_code)
values
  ('d0000000-0000-4000-8000-000000000001', 'CGOLD01', 'EN2026GV001', 'Harbor Rentals',   'CAD'),
  ('d0000000-0000-4000-8000-000000000002', 'CGOLD01', 'EN2026GV002', 'Northline Supply', 'USD');

-- Posts one journal entry with its lines and ledger rows. Each line is
-- {"a": account code, "d"/"c": base debit/credit, "td"/"tc": transaction
-- debit/credit (default: base / rate), "pt"/"p": party type/id, "r": posting role}.
create function pg_temp.post(
  p_no int, p_source_type text, p_source_id uuid, p_date date,
  p_ccy text, p_rate numeric, p_lines jsonb, p_status text default 'posted')
returns void language plpgsql as $fn$
declare
  v_je uuid := ('10000000-0000-4000-8000-' || lpad(p_no::text, 12, '0'))::uuid;
  v_at timestamptz := (p_date + time '12:00') at time zone 'UTC';
  v_line uuid;
  v_n int := 0;
  l jsonb;
  d numeric; c numeric; td numeric; tc numeric;
begin
  insert into journal_entries (
    id, company_id, entity_number, display_number, status, source_type, source_id,
    transaction_currency_code, base_currency_code, exchange_rate, exchange_rate_date,
    exchange_rate_source, posting_run_id, idempotency_key, posted_at, voided_at,
    created_by_user_id, created_at)
  values (
    v_je, 'CGOLD01', 'EN2026J' || lpad(p_no::text, 4, '0'), 'JE-' || lpad(p_no::text, 6, '0'),
    p_status, p_source_type, p_source_id, p_ccy, 'CAD', p_rate, p_date,
    case when p_ccy = 'CAD' then 'identity' else 'manual' end, v_je, 'golden:' || p_no, v_at,
    case when p_status = 'voided' then v_at end, 'UGOLD01', v_at);

  for l in select value from jsonb_array_elements(p_lines) loop
    v_n := v_n + 1;
    v_line := ('11000000-0000-4000-8000-' || lpad((p_no * 100 + v_n)::text, 12, '0'))::uuid;
    d := coalesce((l->>'d')::numeric, 0);
    c := coalesce((l->>'c')::numeric, 0);
    td := coalesce((l->>'td')::numeric, round(d / p_rate, 2));
    tc := coalesce((l->>'tc')::numeric, round(c / p_rate, 2));

    insert into journal_entry_lines (
      id, company_id, journal_entry_id, line_number, account_id, description,
      party_type, party_id, tx_debit, tx_credit, debit, credit, posting_role, created_at)
    select v_line, 'CGOLD01', v_je, v_n, a.id, l->>'m', l->>'pt', (l->>'p')::uuid, td, tc, d, c, l->>'r', v_at
    from accounts a where a.company_id = 'CGOLD01' and a.code = l->>'a';
    if not found then raise exception 'unknown account %', l->>'a'; end if;

    insert into ledger_entries (
      id, company_id, journal_entry_id, journal_entry_line_id, posting_date, account_id,
      debit, credit, transaction_currency_code, tx_debit, tx_credit, created_at)
    select ('12000000-0000-4000-8000-' || lpad((p_no * 100 + v_n)::text, 12, '0'))::uuid,
           'CGOLD01', v_je, v_line, p_date, account_id, d, c, p_ccy, td, tc, v_at
    from journal_entry_lines where id = v_line;
  end loop;

  update journal_entries je
     set total_tx_debit = s.td, total_tx_credit = s.tc, total_debit = s.d, total_credit = s.c
    from (select sum(tx_debit) td, sum(tx_credit) tc, sum(debit) d, sum(credit) c
            from journal_entry_lines where journal_entry_id = v_je) s
   where je.id = v_je;
end
$fn$;

-- Source documents ------------------------------------------------------------

insert into invoices (
  id, company_id, entity_number, invoice_number, customer_id, status, invoice_date, due_date,
  document_currency_code, base_currency_code, fx_rate, fx_requested_date, fx_effective_date, fx_source,
  subtotal_amount, tax_amount, total_amount, posted_at, created_by_user_id)
values
  ('e0000000-0000-4000-8000-000000000001', 'CGOLD01', 'EN2026GI001', 'INV-1001', 'c0000000-0000-4000-8000-000000000001', 'paid',
   '2025-03-15', '2025-04-14', 'CAD', 'CAD', 1, '2025-03-15', '2025-03-15', 'identity', 10000, 500, 10500, '2025-03-15 12:00Z', 'UGOLD01'),
  ('e0000000-0000-4000-8000-000000000002', 'CGOLD01', 'EN2026GI002', 'INV-1002', 'c0000000-0000-4000-8000-000000000002', 'partially_paid',
   '2026-01-15', '2026-02-14', 'USD', 'CAD', 1.35, '2026-01-15', '2026-01-15', 'manual', 2000, 0, 2000, '2026-01-15 12:00Z', 'UGOLD01'),
  ('e0000000-0000-4000-8000-000000000003', 'CGOLD01', 'EN2026GI003', 'INV-1003', 'c0000000-0000-4000-8000-000000000001', 'partially_paid',
   '2026-03-10', '2026-04-09', 'CAD', 'CAD', 1, '2026-03-10', '2026-03-10', 'identity', 4000, 0, 4000, '2026-03-10 12:00Z', 'UGOLD01'),
  -- Reversed on 2026-04-25: the reverse flow posts a compensating entry and
  -- flips the invoice status; it leaves the open item as it was.
  ('e0000000-0000-4000-8000-000000000004', 'CGOLD01', 'EN2026GI004', 'INV-1004', 'c0000000-0000-4000-8000-000000000003', 'reversed',
   '2026-04-20', '2026-05-20', 'CAD', 'CAD', 1, '2026-04-20', '2026-04-20', 'identity', 1200, 0, 1200, '2026-04-20 12:00Z', 'UGOLD01'),
  ('e0000000-0000-4000-8000-000000000005', 'CGOLD01', 'EN2026GI005', 'INV-1005', 'c0000000-0000-4000-8000-000000000001', 'posted',
   '2026-07-15', '2026-08-14', 'CAD', 'CAD', 1, '2026-07-15', '2026-07-15', 'identity', 900, 0, 900, '2026-07-15 12:00Z', 'UGOLD01');

insert into credit_notes (
  id, company_id, entity_number, credit_note_number, customer_id, status, credit_note_date, due_date,
  document_currency_code, base_currency_code, fx_rate, fx_requested_date, fx_effective_date, fx_source,
  subtotal_amount, tax_amount, total_amount, posted_at, created_by_user_id)
values
  ('e0000000-0000-4000-8000-000000000011', 'CGOLD01', 'EN2026GN001', 'CN-1001', 'c0000000-0000-4000-8000-000000000001', 'applied',
   '2026-04-05', '2026-04-05', 'CAD', 'CAD', 1, '2026-04-05', '2026-04-05', 'identity', 500, 0, 500, '2026-04-05 12:00Z', 'UGOLD01');

insert into receive_payments (
  id, company_id, entity_number, payment_number, customer_id, status, payment_date, bank_account_id,
  document_currency_code, base_currency_code, fx_rate, fx_requested_date, fx_effective_date, fx_source,
  total_amount, posted_at, created_by_user_id)
values
  ('e0000000-0000-4000-8000-000000000021', 'CGOLD01', 'EN2026GP001', 'PMT-1001', 'c0000000-0000-4000-8000-000000000001', 'posted',
   '2025-04-10', 'a0000000-0000-4000-8000-000000000001', 'CAD', 'CAD', 1, '2025-04-10', '2025-04-10', 'identity', 10500, '2025-04-10 12:00Z', 'UGOLD01'),
  ('e0000000-0000-4000-8000-000000000022', 'CGOLD01', 'EN2026GP002', 'PMT-1002', 'c0000000-0000-4000-8000-000000000002', 'posted',
   '2026-02-20', 'a0000000-0000-4000-8000-000000000002', 'USD', 'CAD', 1.40, '2026-02-20', '2026-02-20', 'manual', 800, '2026-02-20 12:00Z', 'UGOLD01'),
  ('e0000000-0000-4000-8000-000000000023', 'CGOLD01', 'EN2026GP003', 'PMT-1003', 'c0000000-0000-4000-8000-000000000001', 'posted',
   '2026-05-15', 'a0000000-0000-4000-8000-000000000001', 'CAD', 'CAD', 1, '2026-05-15', '2026-05-15', 'identity', 1500, '2026-05-15 12:00Z', 'UGOLD01');

insert into credit_applications (
  id, company_id, entity_number, application_number, customer_id, status, application_date,
  document_currency_code, base_currency_code, total_amount, posted_at, created_by_user_id)
values
  ('e0000000-0000-4000-8000-000000000031', 'CGOLD01', 'EN2026GK001', 'CA-1001', 'c0000000-0000-4000-8000-000000000001', 'posted',
   '2026-04-06', 'CAD', 'CAD', 500, '2026-04-06 12:00Z', 'UGOLD01');

insert into bills (
  id, company_id, entity_number, bill_number, vendor_id, status, bill_date, due_date,
  document_currency_code, base_currency_code, fx_rate, fx_requested_date, fx_effective_date, fx_source,
  subtotal_amount, tax_amount, total_amount, posted_at, created_by_user_id)
values
  ('e0000000-0000-4000-8000-000000000041', 'CGOLD01', 'EN2026GB001', 'BILL-2001', 'd0000000-0000-4000-8000-000000000001', 'paid',
   '2025-06-01', '2025-06-30', 'CAD', 'CAD', 1, '2025-06-01', '2025-06-01', 'identity', 3000, 0, 3000, '2025-06-01 12:00Z', 'UGOLD01'),
  ('e0000000-0000-4000-8000-000000000042', 'CGOLD01', 'EN2026GB002', 'BILL-2002', 'd0000000-0000-4000-8000-000000000001', 'partially_paid',
   '2026-05-01', '2026-05-31', 'CAD', 'CAD', 1, '2026-05-01', '2026-05-01', 'identity', 3000, 0, 3000, '2026-05-01 12:00Z', 'UGOLD01'),
  ('e0000000-0000-4000-8000-000000000043', 'CGOLD01', 'EN2026GB003', 'BILL-2003', 'd0000000-0000-4000-8000-000000000002', 'posted',
   '2026-06-05', '2026-07-05', 'USD', 'CAD', 1.37, '2026-06-05', '2026-06-05', 'manual', 1000, 0, 1000, '2026-06-05 12:00Z', 'UGOLD01'),
  -- Reversed: like INV-1004, the open item is left as it was.
  ('e0000000-0000-4000-8000-000000000044', 'CGOLD01', 'EN2026GB004', 'BILL-2004', 'd0000000-0000-4000-8000-000000000001', 'reversed',
   '2026-06-01', '2026-07-01', 'CAD', 'CAD', 1, '2026-06-01', '2026-06-01', 'identity', 400, 0, 400, '2026-06-01 12:00Z', 'UGOLD01');

insert into pay_bills (
  id, company_id, entity_number, payment_number, vendor_id, status, payment_date, bank_account_id,
  document_currency_code, base_currency_code, fx_rate, fx_requested_date, fx_effective_date, fx_source,
  total_amount, posted_at, created_by_user_id)
values
  ('e0000000-0000-4000-8000-000000000051', 'CGOLD01', 'EN2026GQ001', 'BP-2001', 'd0000000-0000-4000-8000-000000000001', 'posted',
   '2025-06-20', 'a0000000-0000-4000-8000-000000000001', 'CAD', 'CAD', 1, '2025-06-20', '2025-06-20', 'identity', 3000, '2025-06-20 12:00Z', 'UGOLD01'),
  ('e0000000-0000-4000-8000-000000000052', 'CGOLD01', 'EN2026GQ002', 'BP-2002', 'd0000000-0000-4000-8000-000000000001', 'posted',
   '2026-06-10', 'a0000000-0000-4000-8000-000000000001', 'CAD', 'CAD', 1, '2026-06-10', '2026-06-10', 'identity', 1000, '2026-06-10 12:00Z', 'UGOLD01');

insert into expenses (
  id, company_id, expense_number, status, payee_kind, payee_name_freeform, payment_account_id, payment_method,
  transaction_currency_code, base_currency_code, payment_date, subtotal_amount, total_amount,
  posted_journal_entry_id, created_by_user_id)
values
  ('e0000000-0000-4000-8000-000000000061', 'CGOLD01', 'EXP-3001', 'posted', 'other', 'Corner Stationers',
   'a0000000-0000-4000-8000-000000000001', 'debit_card', 'CAD', 'CAD', '2025-11-05', 250, 250,
   '10000000-0000-4000-8000-000000000006', 'UGOLD01'),
  ('e0000000-0000-4000-8000-000000000062', 'CGOLD01', 'EXP-3002', 'posted', 'other', 'Corner Stationers',
   'a0000000-0000-4000-8000-000000000001', 'debit_card', 'CAD', 'CAD', '2026-06-15', 180, 180,
   '10000000-0000-4000-8000-000000000020', 'UGOLD01');

-- Journal entries, in date order (internal numbers J00001.. follow) ----------

select pg_temp.post(1, 'manual_journal', 'e0000000-0000-4000-8000-000000000081', '2025-01-02', 'CAD', 1,
  '[{"a":"10100","d":50000,"m":"Owner investment"},{"a":"30000","c":50000,"m":"Owner investment"}]');
select pg_temp.post(2, 'invoice', 'e0000000-0000-4000-8000-000000000001', '2025-03-15', 'CAD', 1,
  '[{"a":"12000","d":10500,"pt":"customer","p":"c0000000-0000-4000-8000-000000000001"},
    {"a":"40000","c":10000,"m":"Design services"},{"a":"23000","c":500,"m":"Sales tax"}]');
select pg_temp.post(3, 'receive_payment', 'e0000000-0000-4000-8000-000000000021', '2025-04-10', 'CAD', 1,
  '[{"a":"10100","d":10500},{"a":"12000","c":10500,"pt":"customer","p":"c0000000-0000-4000-8000-000000000001"}]');
select pg_temp.post(4, 'bill', 'e0000000-0000-4000-8000-000000000041', '2025-06-01', 'CAD', 1,
  '[{"a":"60000","d":3000,"m":"June rent"},{"a":"20000","c":3000,"pt":"vendor","p":"d0000000-0000-4000-8000-000000000001"}]');
select pg_temp.post(5, 'pay_bill', 'e0000000-0000-4000-8000-000000000051', '2025-06-20', 'CAD', 1,
  '[{"a":"20000","d":3000,"pt":"vendor","p":"d0000000-0000-4000-8000-000000000001"},{"a":"10100","c":3000}]');
select pg_temp.post(6, 'expense', 'e0000000-0000-4000-8000-000000000061', '2025-11-05', 'CAD', 1,
  '[{"a":"61000","d":250,"m":"Printer paper"},{"a":"10100","c":250}]');
select pg_temp.post(7, 'invoice', 'e0000000-0000-4000-8000-000000000002', '2026-01-15', 'USD', 1.35,
  '[{"a":"12000","d":2700,"pt":"customer","p":"c0000000-0000-4000-8000-000000000002"},
    {"a":"40000","c":2700,"m":"Consulting (USD 2,000.00)"}]');
-- USD 800.00 received at 1.40; the receivable is relieved at the invoice rate
-- (800.00 x 1.35 = 1,080.00) and the 40.00 difference is a realized gain.
select pg_temp.post(8, 'receive_payment', 'e0000000-0000-4000-8000-000000000022', '2026-02-20', 'USD', 1.40,
  '[{"a":"10200","d":1120},{"a":"12000","c":1080,"tc":800,"pt":"customer","p":"c0000000-0000-4000-8000-000000000002"},
    {"a":"48000","c":40,"tc":0,"r":"fx:realized_gain"}]');
select pg_temp.post(9, 'invoice', 'e0000000-0000-4000-8000-000000000003', '2026-03-10', 'CAD', 1,
  '[{"a":"12000","d":4000,"pt":"customer","p":"c0000000-0000-4000-8000-000000000001"},{"a":"40000","c":4000,"m":"Brand refresh"}]');
-- USD 1,200.00 still open, remeasured at 1.38: 1,656.00 - 1,620.00 = 36.00 unrealized gain.
select pg_temp.post(10, 'fx_revaluation', 'e0000000-0000-4000-8000-000000000071', '2026-03-31', 'USD', 1.38,
  '[{"a":"12000","d":36,"td":0,"pt":"customer","p":"c0000000-0000-4000-8000-000000000002"},{"a":"48000","c":36,"tc":0}]');
select pg_temp.post(11, 'credit_note', 'e0000000-0000-4000-8000-000000000011', '2026-04-05', 'CAD', 1,
  '[{"a":"40000","d":500,"m":"Scope reduction"},{"a":"12000","c":500,"pt":"customer","p":"c0000000-0000-4000-8000-000000000001"}]');
select pg_temp.post(12, 'invoice', 'e0000000-0000-4000-8000-000000000004', '2026-04-20', 'CAD', 1,
  '[{"a":"12000","d":1200,"pt":"customer","p":"c0000000-0000-4000-8000-000000000003"},{"a":"40000","c":1200,"m":"Workshop"}]');
-- The reversal posts on the original invoice date.
select pg_temp.post(13, 'invoice_reversal', 'e0000000-0000-4000-8000-000000000004', '2026-04-20', 'CAD', 1,
  '[{"a":"40000","d":1200,"m":"Workshop"},{"a":"12000","c":1200,"pt":"customer","p":"c0000000-0000-4000-8000-000000000003"}]');
select pg_temp.post(14, 'bill', 'e0000000-0000-4000-8000-000000000042', '2026-05-01', 'CAD', 1,
  '[{"a":"60000","d":3000,"m":"May rent"},{"a":"20000","c":3000,"pt":"vendor","p":"d0000000-0000-4000-8000-000000000001"}]');
select pg_temp.post(15, 'receive_payment', 'e0000000-0000-4000-8000-000000000023', '2026-05-15', 'CAD', 1,
  '[{"a":"10100","d":1500},{"a":"12000","c":1500,"pt":"customer","p":"c0000000-0000-4000-8000-000000000001"}]');
-- A manual journal voided later: the original keeps its rows (status voided)
-- and a compensating entry with the same source posts on the same date.
select pg_temp.post(16, 'manual_journal', 'e0000000-0000-4000-8000-000000000082', '2026-05-20', 'CAD', 1,
  '[{"a":"61000","d":300,"m":"Duplicate supplies entry"},{"a":"10100","c":300,"m":"Duplicate supplies entry"}]', 'voided');
select pg_temp.post(17, 'manual_journal_void', 'e0000000-0000-4000-8000-000000000082', '2026-05-20', 'CAD', 1,
  '[{"a":"10100","d":300,"m":"Duplicate supplies entry"},{"a":"61000","c":300,"m":"Duplicate supplies entry"}]');
select pg_temp.post(18, 'bill', 'e0000000-0000-4000-8000-000000000043', '2026-06-05', 'USD', 1.37,
  '[{"a":"50000","d":1370,"m":"Components (USD 1,000.00)"},{"a":"20000","c":1370,"pt":"vendor","p":"d0000000-0000-4000-8000-000000000002"}]');
select pg_temp.post(19, 'pay_bill', 'e0000000-0000-4000-8000-000000000052', '2026-06-10', 'CAD', 1,
  '[{"a":"20000","d":1000,"pt":"vendor","p":"d0000000-0000-4000-8000-000000000001"},{"a":"10100","c":1000}]');
select pg_temp.post(20, 'expense', 'e0000000-0000-4000-8000-000000000062', '2026-06-15', 'CAD', 1,
  '[{"a":"61000","d":180,"m":"Toner"},{"a":"10100","c":180}]');
-- After both test as-of dates: must not appear in any report.
select pg_temp.post(21, 'invoice', 'e0000000-0000-4000-8000-000000000005', '2026-07-15', 'CAD', 1,
  '[{"a":"12000","d":900,"pt":"customer","p":"c0000000-0000-4000-8000-000000000001"},{"a":"40000","c":900,"m":"Retainer"}]');

-- Added later, so numbered after the others; dated 2026-06-01 (before the as-of dates).
select pg_temp.post(22, 'bill', 'e0000000-0000-4000-8000-000000000044', '2026-06-01', 'CAD', 1,
  '[{"a":"61000","d":400,"m":"Shelving"},{"a":"20000","c":400,"pt":"vendor","p":"d0000000-0000-4000-8000-000000000001"}]');
select pg_temp.post(23, 'bill_reversal', 'e0000000-0000-4000-8000-000000000044', '2026-06-01', 'CAD', 1,
  '[{"a":"20000","d":400,"pt":"vendor","p":"d0000000-0000-4000-8000-000000000001"},{"a":"61000","c":400,"m":"Shelving"}]');

-- Open items and settlements -----------------------------------------------------

insert into ar_open_items (
  id, company_id, customer_id, source_type, source_id, balance_side, document_currency_code, base_currency_code,
  original_amount_tx, original_amount_base, open_amount_tx, open_amount_base, status, due_date)
values
  ('f0000000-0000-4000-8000-000000000001', 'CGOLD01', 'c0000000-0000-4000-8000-000000000001', 'invoice', 'e0000000-0000-4000-8000-000000000001',
   'debit', 'CAD', 'CAD', 10500, 10500, 0, 0, 'closed', '2025-04-14'),
  ('f0000000-0000-4000-8000-000000000002', 'CGOLD01', 'c0000000-0000-4000-8000-000000000002', 'invoice', 'e0000000-0000-4000-8000-000000000002',
   'debit', 'USD', 'CAD', 2000, 2700, 1200, 1620, 'partially_applied', '2026-02-14'),
  ('f0000000-0000-4000-8000-000000000003', 'CGOLD01', 'c0000000-0000-4000-8000-000000000001', 'invoice', 'e0000000-0000-4000-8000-000000000003',
   'debit', 'CAD', 'CAD', 4000, 4000, 2000, 2000, 'partially_applied', '2026-04-09'),
  ('f0000000-0000-4000-8000-000000000004', 'CGOLD01', 'c0000000-0000-4000-8000-000000000003', 'invoice', 'e0000000-0000-4000-8000-000000000004',
   'debit', 'CAD', 'CAD', 1200, 1200, 1200, 1200, 'open', '2026-05-20'),
  ('f0000000-0000-4000-8000-000000000005', 'CGOLD01', 'c0000000-0000-4000-8000-000000000001', 'invoice', 'e0000000-0000-4000-8000-000000000005',
   'debit', 'CAD', 'CAD', 900, 900, 900, 900, 'open', '2026-08-14'),
  ('f0000000-0000-4000-8000-000000000011', 'CGOLD01', 'c0000000-0000-4000-8000-000000000001', 'credit_note', 'e0000000-0000-4000-8000-000000000011',
   'credit', 'CAD', 'CAD', 500, 500, 0, 0, 'closed', '2026-04-05');

insert into ap_open_items (
  id, company_id, vendor_id, source_type, source_id, balance_side, document_currency_code, base_currency_code,
  original_amount_tx, original_amount_base, open_amount_tx, open_amount_base, status, due_date)
values
  ('f0000000-0000-4000-8000-000000000041', 'CGOLD01', 'd0000000-0000-4000-8000-000000000001', 'bill', 'e0000000-0000-4000-8000-000000000041',
   'credit', 'CAD', 'CAD', 3000, 3000, 0, 0, 'closed', '2025-06-30'),
  ('f0000000-0000-4000-8000-000000000042', 'CGOLD01', 'd0000000-0000-4000-8000-000000000001', 'bill', 'e0000000-0000-4000-8000-000000000042',
   'credit', 'CAD', 'CAD', 3000, 3000, 2000, 2000, 'partially_applied', '2026-05-31'),
  ('f0000000-0000-4000-8000-000000000043', 'CGOLD01', 'd0000000-0000-4000-8000-000000000002', 'bill', 'e0000000-0000-4000-8000-000000000043',
   'credit', 'USD', 'CAD', 1000, 1370, 1000, 1370, 'open', '2026-07-05'),
  ('f0000000-0000-4000-8000-000000000044', 'CGOLD01', 'd0000000-0000-4000-8000-000000000001', 'bill', 'e0000000-0000-4000-8000-000000000044',
   'credit', 'CAD', 'CAD', 400, 400, 400, 400, 'open', '2026-07-01');

insert into settlement_applications (
  id, company_id, application_type, source_type, source_id, target_open_item_type, target_open_item_id,
  applied_amount_tx, applied_amount_base, settlement_fx_rate, realized_fx_amount, created_at, created_by_user_id)
values
  ('b0000000-0000-4000-8000-000000000001', 'CGOLD01', 'receive_payment', 'receive_payment', 'e0000000-0000-4000-8000-000000000021',
   'ar_open_item', 'f0000000-0000-4000-8000-000000000001', 10500, 10500, null, null, '2025-04-10 12:00Z', 'UGOLD01'),
  ('b0000000-0000-4000-8000-000000000002', 'CGOLD01', 'receive_payment', 'receive_payment', 'e0000000-0000-4000-8000-000000000022',
   'ar_open_item', 'f0000000-0000-4000-8000-000000000002', 800, 1080, 1.40, 40, '2026-02-20 12:00Z', 'UGOLD01'),
  ('b0000000-0000-4000-8000-000000000003', 'CGOLD01', 'credit_application', 'credit_application', 'e0000000-0000-4000-8000-000000000031',
   'ar_open_item', 'f0000000-0000-4000-8000-000000000003', 500, 500, null, null, '2026-04-06 12:00Z', 'UGOLD01'),
  ('b0000000-0000-4000-8000-000000000004', 'CGOLD01', 'credit_application', 'credit_application', 'e0000000-0000-4000-8000-000000000031',
   'ar_open_item', 'f0000000-0000-4000-8000-000000000011', 500, 500, null, null, '2026-04-06 12:00Z', 'UGOLD01'),
  ('b0000000-0000-4000-8000-000000000005', 'CGOLD01', 'receive_payment', 'receive_payment', 'e0000000-0000-4000-8000-000000000023',
   'ar_open_item', 'f0000000-0000-4000-8000-000000000003', 1500, 1500, null, null, '2026-05-15 12:00Z', 'UGOLD01'),
  ('b0000000-0000-4000-8000-000000000006', 'CGOLD01', 'pay_bill', 'pay_bill', 'e0000000-0000-4000-8000-000000000051',
   'ap_open_item', 'f0000000-0000-4000-8000-000000000041', 3000, 3000, null, null, '2025-06-20 12:00Z', 'UGOLD01'),
  ('b0000000-0000-4000-8000-000000000007', 'CGOLD01', 'pay_bill', 'pay_bill', 'e0000000-0000-4000-8000-000000000052',
   'ap_open_item', 'f0000000-0000-4000-8000-000000000042', 1000, 1000, null, null, '2026-06-10 12:00Z', 'UGOLD01');

insert into fx_revaluation_batches (
  id, company_id, entity_number, display_number, status, revaluation_date, transaction_currency_code, base_currency_code,
  fx_rate, rate_type, fx_requested_date, fx_effective_date, fx_source, posted_at, created_by_user_id)
values
  ('e0000000-0000-4000-8000-000000000071', 'CGOLD01', 'EN2026GR001', 'FXRV-000001', 'posted', '2026-03-31', 'USD', 'CAD',
   1.38, 'closing', '2026-03-31', '2026-03-31', 'manual', '2026-03-31 12:00Z', 'UGOLD01');

insert into fx_revaluation_batch_lines (
  id, company_id, fx_revaluation_batch_id, line_number, target_open_item_type, target_open_item_id, target_balance_side,
  target_control_account_id, offset_account_id, party_id, description, open_amount_tx, carrying_amount_base,
  revalued_amount_base, unrealized_fx_amount, applied_at)
values
  ('e1000000-0000-4000-8000-000000000071', 'CGOLD01', 'e0000000-0000-4000-8000-000000000071', 1, 'ar_open_item',
   'f0000000-0000-4000-8000-000000000002', 'debit', 'a0000000-0000-4000-8000-000000000003', 'a0000000-0000-4000-8000-000000000008',
   'c0000000-0000-4000-8000-000000000002', 'INV-1002 remeasured at 1.38', 1200, 1620, 1656, 36, '2026-03-31 12:00Z');

commit;
