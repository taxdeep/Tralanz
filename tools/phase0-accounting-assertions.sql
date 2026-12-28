-- =============================================================================
-- Phase 0 / L3 会计不变式只读断言集 (A1-A5)
-- 依据 TRALANZ_POSTGRESQL_MIGRATION_DRAFT.sql 实际列名定稿 (2026-12-27)
-- 只读：仅 SELECT，不修改任何数据；每项期望异常行数 = 0
-- 用法：对独立测试库克隆执行 psql -v ON_ERROR_STOP=1 -f tools/phase0-accounting-assertions.sql
-- =============================================================================

-- A1 借贷平衡：任何分录行的借贷合计必须相等
select 'A1_jel_balanced' as assertion, count(*) as anomaly_rows
from journal_entries je
join (
  select journal_entry_id, sum(debit) as d, sum(credit) as c
  from journal_entry_lines
  group by journal_entry_id
) l on l.journal_entry_id = je.id
where l.d <> l.c;

-- A1b 分录头合计与行合计一致
select 'A1b_je_header_totals' as assertion, count(*) as anomaly_rows
from journal_entries je
join (
  select journal_entry_id, sum(debit) as d, sum(credit) as c
  from journal_entry_lines
  group by journal_entry_id
) l on l.journal_entry_id = je.id
where je.total_debit <> l.d or je.total_credit <> l.c;

-- A2 孤儿过账行：ledger_entries 必须关联到已存在分录行，且同属一张分录
select 'A2_orphan_ledger_entries' as assertion, count(*) as anomaly_rows
from ledger_entries le
left join journal_entry_lines jl on jl.id = le.journal_entry_line_id
where jl.id is null or jl.journal_entry_id <> le.journal_entry_id;

-- A3 多币种凭证快照完备：原币≠本位币的已过账分录须有 FX 快照或来源标记
select 'A3_fx_snapshot_present' as assertion, count(*) as anomaly_rows
from journal_entries je
where je.status = 'posted'
  and je.transaction_currency_code <> je.base_currency_code
  and je.fx_rate_snapshot_id is null
  and (je.exchange_rate_source is null or je.exchange_rate_source = '');

-- A4 开项与核销一致：AR/AP 开项的未核销额非负（原币 + 本位币）
select 'A4_ar_open_items_nonneg' as assertion, count(*) as anomaly_rows
from ar_open_items
where open_amount_tx < 0 or open_amount_base < 0;

select 'A4_ap_open_items_nonneg' as assertion, count(*) as anomaly_rows
from ap_open_items
where open_amount_tx < 0 or open_amount_base < 0;

-- A5 已用科目本位币锁定：已过账分录的本位币快照须与账簿本位币一致
select 'A5_base_currency_snapshot' as assertion, count(*) as anomaly_rows
from journal_entries je
join companies c on c.id = je.company_id
where je.status = 'posted'
  and je.base_currency_code <> c.base_currency_code;

-- A5b 过账行与分录行的本位币金额一致
select 'A5b_ledger_vs_line_amounts' as assertion, count(*) as anomaly_rows
from ledger_entries le
join journal_entry_lines jl on jl.id = le.journal_entry_line_id
where le.debit <> jl.debit or le.credit <> jl.credit;
