using Citus.Accounting.Application.Integrity;
using Citus.Accounting.Infrastructure.Persistence;
using Npgsql;

namespace Citus.Accounting.Infrastructure.Integrity;

/// <summary>
/// Row-level ledger checks. Every query is read-only and returns one row per
/// finding: (subject, detail, difference). Amounts compare at half a cent.
/// </summary>
internal static class LedgerRowChecks
{
    private sealed record Check(string Key, IntegritySeverity Severity, string Sql);

    private static readonly Check[] Checks =
    [
        // A posted entry's ledger rows must balance in base currency.
        new("journal_unbalanced", IntegritySeverity.Error, """
            select coalesce(je.internal_number, je.display_number, je.id::text),
                   'Ledger debits ' || to_char(sum(le.debit), 'FM999,999,999,990.00') || ' vs credits ' || to_char(sum(le.credit), 'FM999,999,999,990.00'),
                   sum(le.debit) - sum(le.credit)
            from journal_entries je
            join ledger_entries le on le.journal_entry_id = je.id
            where je.company_id = @company
            group by je.id, je.internal_number, je.display_number
            having abs(sum(le.debit) - sum(le.credit)) >= 0.005
            """),

        // The ledger is derived from the entry lines; both must carry the same amounts.
        new("ledger_lines_mismatch", IntegritySeverity.Error, """
            select coalesce(je.internal_number, je.display_number, je.id::text),
                   'Lines ' || to_char(l.d, 'FM999,999,999,990.00') || '/' || to_char(l.c, 'FM999,999,999,990.00')
                     || ' vs ledger ' || to_char(coalesce(g.d, 0), 'FM999,999,999,990.00') || '/' || to_char(coalesce(g.c, 0), 'FM999,999,999,990.00'),
                   l.d - coalesce(g.d, 0)
            from journal_entries je
            join (select journal_entry_id, sum(debit) d, sum(credit) c from journal_entry_lines where company_id = @company group by 1) l
              on l.journal_entry_id = je.id
            left join (select journal_entry_id, sum(debit) d, sum(credit) c from ledger_entries where company_id = @company group by 1) g
              on g.journal_entry_id = je.id
            where je.company_id = @company and je.status <> 'draft'
              and (abs(l.d - coalesce(g.d, 0)) >= 0.005 or abs(l.c - coalesce(g.c, 0)) >= 0.005)
            """),

        // Header totals are a cache of the lines.
        new("journal_header_mismatch", IntegritySeverity.Error, """
            select coalesce(je.internal_number, je.display_number, je.id::text),
                   'Header ' || to_char(je.total_debit, 'FM999,999,999,990.00') || '/' || to_char(je.total_credit, 'FM999,999,999,990.00')
                     || ' vs lines ' || to_char(l.d, 'FM999,999,999,990.00') || '/' || to_char(l.c, 'FM999,999,999,990.00'),
                   je.total_debit - l.d
            from journal_entries je
            join (select journal_entry_id, sum(debit) d, sum(credit) c from journal_entry_lines where company_id = @company group by 1) l
              on l.journal_entry_id = je.id
            where je.company_id = @company and je.status <> 'draft'
              and (abs(je.total_debit - l.d) >= 0.005 or abs(je.total_credit - l.c) >= 0.005)
            """),

        // A voided or reversed entry keeps its rows; its compensating entry must cancel them account by account.
        new("void_not_netted", IntegritySeverity.Error, """
            select coalesce(o.internal_number, o.display_number, o.id::text),
                   initcap(o.status) || ' entry leaves ' || to_char(sum(abs(n.net)), 'FM999,999,999,990.00') || ' uncancelled across ' || count(*) || ' account(s)',
                   sum(abs(n.net))
            from journal_entries o
            join lateral (
              select le.account_id, sum(le.debit - le.credit) as net
              from ledger_entries le
              where le.company_id = o.company_id
                and (le.journal_entry_id = o.id
                     or le.journal_entry_id in (
                       select c.id from journal_entries c
                       where c.company_id = o.company_id and c.source_id = o.source_id and c.id <> o.id
                         and c.source_type in ('manual_journal_void', o.source_type || '_reversal')))
              group by le.account_id
            ) n on abs(n.net) >= 0.005
            where o.company_id = @company and o.status in ('voided', 'reversed')
            group by o.id, o.internal_number, o.display_number, o.status
            """),

        // Ledger rows must stay inside their company.
        new("cross_company_row", IntegritySeverity.Error, """
            select le.id::text, 'Ledger row points at an entry or account of another company', le.debit - le.credit
            from ledger_entries le
            left join journal_entries je on je.id = le.journal_entry_id
            left join accounts a on a.id = le.account_id
            where le.company_id = @company
              and (je.company_id is distinct from le.company_id or a.company_id is distinct from le.company_id)
            """),

        // Foreign-currency rows: base = tx x entry rate. Skipped: entries with realized FX lines and
        // receivable/payable settlement rows (they carry historical rates) and imported history
        // (converted line by line; the header rate is only indicative).
        new("fx_rate_mismatch", IntegritySeverity.Warning, """
            select coalesce(je.internal_number, je.display_number, je.id::text) || ' / ' || a.code,
                   'Base ' || to_char(le.debit + le.credit, 'FM999,999,999,990.00') || ' vs '
                     || to_char(le.tx_debit + le.tx_credit, 'FM999,999,999,990.00') || ' ' || le.transaction_currency_code
                     || ' x ' || je.exchange_rate::text,
                   (le.debit + le.credit) - round((le.tx_debit + le.tx_credit) * je.exchange_rate, 2)
            from ledger_entries le
            join journal_entries je on je.id = le.journal_entry_id
            join companies co on co.id = le.company_id
            join accounts a on a.id = le.account_id
            where le.company_id = @company
              and le.transaction_currency_code <> co.base_currency_code
              and je.transaction_currency_code = le.transaction_currency_code
              and (le.tx_debit + le.tx_credit) <> 0
              and je.import_reference_number is null
              and a.detail_type not in ('accounts_receivable', 'accounts_payable')
              and abs((le.debit + le.credit) - round((le.tx_debit + le.tx_credit) * je.exchange_rate, 2)) > 0.01
              and not exists (
                select 1 from journal_entry_lines fx
                where fx.journal_entry_id = je.id and coalesce(fx.posting_role, '') like 'fx:%')
            """),

        // Open items: open amount within the original amount and on the same side.
        new("open_item_inconsistent", IntegritySeverity.Warning, """
            select oi.source_type || ' ' || oi.source_id::text,
                   'Open ' || to_char(oi.open_amount_tx, 'FM999,999,999,990.00') || ' vs original ' || to_char(oi.original_amount_tx, 'FM999,999,999,990.00') || ' (receivable)',
                   oi.open_amount_tx - oi.original_amount_tx
            from ar_open_items oi
            where oi.company_id = @company
              and (abs(oi.open_amount_tx) > abs(oi.original_amount_tx) + 0.005 or oi.open_amount_tx * oi.original_amount_tx < 0)
            union all
            select oi.source_type || ' ' || oi.source_id::text,
                   'Open ' || to_char(oi.open_amount_tx, 'FM999,999,999,990.00') || ' vs original ' || to_char(oi.original_amount_tx, 'FM999,999,999,990.00') || ' (payable)',
                   oi.open_amount_tx - oi.original_amount_tx
            from ap_open_items oi
            where oi.company_id = @company
              and (abs(oi.open_amount_tx) > abs(oi.original_amount_tx) + 0.005 or oi.open_amount_tx * oi.original_amount_tx < 0)
            """),

        // Nothing may be posted into a period after it was closed.
        new("closed_period_posting", IntegritySeverity.Warning, """
            select to_char(p.period_start, 'YYYY-MM-DD') || '..' || to_char(p.period_end, 'YYYY-MM-DD'),
                   count(*) || ' ledger row(s) created after the period closed on ' || to_char(p.closed_at, 'YYYY-MM-DD'),
                   sum(le.debit - le.credit)
            from accounting_periods p
            join ledger_entries le
              on le.company_id = p.company_id and le.posting_date between p.period_start and p.period_end and le.created_at > p.closed_at
            where p.company_id = @company and p.status <> 'open' and p.closed_at is not null
            group by p.id, p.period_start, p.period_end, p.closed_at
            """),
    ];

    /// <summary>
    /// Runs every check for one company on a tenant-scoped connection, so the
    /// row-level security policy admits that company's rows only.
    /// </summary>
    public static async Task<IReadOnlyList<IntegrityIssue>> RunAsync(PostgresConnectionFactory connections, string companyId, CancellationToken ct)
    {
        var issues = new List<IntegrityIssue>();
        await using var connection = await connections.OpenWithCompanyAsync(SharedKernel.Identity.CompanyId.Parse(companyId), ct);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await using (var readOnly = new NpgsqlCommand("set transaction read only;", connection, transaction))
        {
            await readOnly.ExecuteNonQueryAsync(ct);
        }

        foreach (var check in Checks)
        {
            await using var command = new NpgsqlCommand(check.Sql, connection, transaction) { CommandTimeout = 300 };
            command.Parameters.AddWithValue("company", companyId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                issues.Add(new IntegrityIssue(
                    companyId,
                    check.Key,
                    check.Severity,
                    reader.IsDBNull(0) ? "-" : reader.GetString(0),
                    reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetDecimal(2)));
            }
        }

        await transaction.RollbackAsync(ct);
        return issues;
    }
}
