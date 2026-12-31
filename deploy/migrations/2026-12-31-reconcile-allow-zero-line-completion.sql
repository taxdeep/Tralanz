-- 2026-12-31: Allow a bank reconciliation to complete with zero cleared lines.
--
-- Scope: relaxes one existing CHECK on bank_reconciliations. No table, column
-- or data is altered.
--
-- Context: a statement period with no bank activity (opening = ending balance,
-- no transactions to clear) is a valid reconciliation. The completion path
-- already handles an empty line set (InsertReconciliationLinesAsync skips the
-- insert), but bank_reconciliations_line_count_chk required line_count > 0 for
-- completed rows, so "Finish now" failed with a 500. The zero-difference CHECK
-- (bank_reconciliations_zero_difference_chk) is unchanged, so an unbalanced
-- reconciliation still cannot complete.
--
-- Idempotent: drop + re-add.
-- Rollback (only if no zero-line completed rows exist):
--   alter table bank_reconciliations drop constraint if exists bank_reconciliations_line_count_chk;
--   alter table bank_reconciliations add constraint bank_reconciliations_line_count_chk
--     check (status <> 'completed' or line_count > 0);

alter table bank_reconciliations
  drop constraint if exists bank_reconciliations_line_count_chk;
alter table bank_reconciliations
  add constraint bank_reconciliations_line_count_chk
  check (line_count >= 0);
