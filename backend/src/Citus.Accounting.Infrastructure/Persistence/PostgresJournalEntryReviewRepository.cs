using Citus.Accounting.Application.Repositories;
using Citus.Accounting.Domain.Common;
using Npgsql;
using SharedKernel.Persistence;

namespace Citus.Accounting.Infrastructure.Persistence;

public sealed class PostgresJournalEntryReviewRepository : IJournalEntryReviewRepository
{
    private readonly PostgresConnectionFactory _connections;
    private readonly PostgresExecutionContextAccessor _executionContextAccessor;

    public PostgresJournalEntryReviewRepository(
        PostgresConnectionFactory connections,
        PostgresExecutionContextAccessor executionContextAccessor)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _executionContextAccessor = executionContextAccessor ?? throw new ArgumentNullException(nameof(executionContextAccessor));
    }

    public async Task<IReadOnlyList<JournalEntryReviewListItem>> ListRecentAsync(
        CompanyId companyId,
        int take,
        CancellationToken cancellationToken)
    {
        var effectiveTake = Math.Clamp(take, 1, 100);

        await using var scope = await PostgresCommandScope.CreateAsync(
            _connections,
            _executionContextAccessor,
            cancellationToken);

        var items = new List<JournalEntryReviewListItem>();

        await using var command = scope.CreateCommand(
            """
            select
              p.id,
              p.company_id,
              p.entity_number,
              p.display_number,
              p.status,
              p.source_type,
              p.source_id,
              p.transaction_currency_code,
              p.base_currency_code,
              p.total_tx_debit,
              p.total_tx_credit,
              p.total_debit,
              p.total_credit,
              p.posted_at,
              p.voided_at,
              p.reversed_at,
              (select le.posting_date
                 from ledger_entries le
                where le.company_id = p.company_id
                  and le.journal_entry_id = p.id
                limit 1) as entry_date,
              (select count(*)::int
                 from journal_entry_lines jel
                where jel.company_id = p.company_id
                  and jel.journal_entry_id = p.id) as line_count,
              (select jel.description
                 from journal_entry_lines jel
                where jel.company_id = p.company_id
                  and jel.journal_entry_id = p.id
                  and coalesce(jel.description, '') <> ''
                order by jel.line_number
                limit 1) as memo
            from (
              select
                je.id,
                je.company_id,
                je.entity_number,
                je.display_number,
                je.status,
                je.source_type,
                je.source_id,
                je.transaction_currency_code,
                je.base_currency_code,
                je.total_tx_debit,
                je.total_tx_credit,
                je.total_debit,
                je.total_credit,
                je.posted_at,
                je.voided_at,
                je.reversed_at,
                je.created_at
              from journal_entries je
              where je.company_id = @company_id
              order by coalesce(je.posted_at, je.created_at) desc, je.display_number desc
              limit @take
            ) p
            order by coalesce(p.posted_at, p.created_at) desc, p.display_number desc;
            """);

        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("take", effectiveTake);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(MapListItem(reader));
        }

        return items;
    }

    public async Task<PagedResult<JournalEntryReviewListItem>> ListRecentPageAsync(
        CompanyId companyId,
        string? query,
        string? sort,
        JournalEntryListFilter filter,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(
            _connections,
            _executionContextAccessor,
            cancellationToken);

        // Every filter except the entry date works on the journal row; the
        // entry date lives on the ledger rows (all rows of an entry share
        // it), so the filtered set carries it and the count, the date filter
        // and the page all read it from there.
        var conditions = new List<string>();
        if (!string.IsNullOrWhiteSpace(query))
        {
            conditions.Add("""
                (je.display_number ilike @query
                 or coalesce(je.source_type, '') ilike @query
                 or je.status ilike @query
                 or exists (select 1 from journal_entry_lines ql
                             where ql.company_id = je.company_id
                               and ql.journal_entry_id = je.id
                               and ql.description ilike @query))
                """);
        }

        const string manual = "je.source_type in ('manual_journal', 'manual_journal_void')";
        const string imported = "(je.source_type like 'quickbooks\\_%' or je.source_type like 'wave\\_%')";
        var kind = filter.Kind?.Trim().ToLowerInvariant() switch
        {
            "manual" => manual,
            "imported" => imported,
            "document" => $"not {manual} and not {imported}",
            _ => null,
        };
        if (kind is not null) conditions.Add(kind);

        var status = filter.Status?.Trim().ToLowerInvariant();
        if (status is "posted" or "voided" or "reversed")
        {
            conditions.Add("je.status = @status");
        }
        else
        {
            status = null;
        }

        var where = string.Concat(conditions.Select(c => " and " + c));
        var dateWhere = "(@from::date is null or f.entry_date >= @from::date) and (@to::date is null or f.entry_date <= @to::date)";

        var orderBy = sort switch
        {
            "oldest" => "coalesce(f.posted_at, f.created_at) asc, f.display_number asc, f.id asc",
            "number" => "f.display_number desc, f.id desc",
            "date" => "f.entry_date desc nulls last, f.display_number desc, f.id desc",
            "date_asc" => "f.entry_date asc nulls last, f.display_number asc, f.id asc",
            _ => "coalesce(f.posted_at, f.created_at) desc, f.display_number desc, f.id desc"
        };

        var filtered = $"""
            filtered as (
              select
                je.id,
                je.company_id,
                je.entity_number,
                je.display_number,
                je.status,
                je.source_type,
                je.source_id,
                je.transaction_currency_code,
                je.base_currency_code,
                je.total_tx_debit,
                je.total_tx_credit,
                je.total_debit,
                je.total_credit,
                je.posted_at,
                je.voided_at,
                je.reversed_at,
                je.created_at,
                (select le.posting_date
                   from ledger_entries le
                  where le.company_id = je.company_id
                    and le.journal_entry_id = je.id
                  limit 1) as entry_date
              from journal_entries je
              where je.company_id = @company_id{where}
            )
            """;

        void Bind(NpgsqlCommand command)
        {
            command.Parameters.AddWithValue("company_id", companyId.Value);
            if (!string.IsNullOrWhiteSpace(query))
            {
                command.Parameters.AddWithValue("query", ListPaging.ContainsPattern(query));
            }
            if (status is not null)
            {
                command.Parameters.AddWithValue("status", status);
            }
            command.Parameters.Add(new NpgsqlParameter("from", NpgsqlTypes.NpgsqlDbType.Date) { Value = (object?)filter.From ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("to", NpgsqlTypes.NpgsqlDbType.Date) { Value = (object?)filter.To ?? DBNull.Value });
        }

        int total;
        await using (var countCommand = scope.CreateCommand($"""
            with {filtered}
            select count(*)::int from filtered f where {dateWhere};
            """))
        {
            Bind(countCommand);
            total = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken) ?? 0);
        }

        // Page first so the line count and memo lookups run for the page
        // rows only. The derived table keeps its LIMIT/OFFSET as a fence.
        var outerOrderBy = orderBy.Replace("f.", "p.");

        var items = new List<JournalEntryReviewListItem>();
        await using (var command = scope.CreateCommand($"""
            with {filtered}
            select
              p.id,
              p.company_id,
              p.entity_number,
              p.display_number,
              p.status,
              p.source_type,
              p.source_id,
              p.transaction_currency_code,
              p.base_currency_code,
              p.total_tx_debit,
              p.total_tx_credit,
              p.total_debit,
              p.total_credit,
              p.posted_at,
              p.voided_at,
              p.reversed_at,
              p.entry_date,
              (select count(*)::int
                 from journal_entry_lines jel
                where jel.company_id = p.company_id
                  and jel.journal_entry_id = p.id) as line_count,
              (select jel.description
                 from journal_entry_lines jel
                where jel.company_id = p.company_id
                  and jel.journal_entry_id = p.id
                  and coalesce(jel.description, '') <> ''
                order by jel.line_number
                limit 1) as memo
            from (
              select f.*
              from filtered f
              where {dateWhere}
              order by {orderBy}
              limit @limit offset @offset
            ) p
            order by {outerOrderBy};
            """))
        {
            Bind(command);
            command.Parameters.AddWithValue("limit", limit);
            command.Parameters.AddWithValue("offset", offset);

            await using var pageReader = await command.ExecuteReaderAsync(cancellationToken);
            while (await pageReader.ReadAsync(cancellationToken))
            {
                items.Add(MapListItem(pageReader));
            }
        }

        return new PagedResult<JournalEntryReviewListItem>(items, total);
    }

    public async Task<JournalEntryReview?> GetAsync(
        CompanyId companyId,
        Guid journalEntryId,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(
            _connections,
            _executionContextAccessor,
            cancellationToken);

        JournalEntryReview? review = null;

        await using (var command = scope.CreateCommand(
                         """
                         select
                           je.id,
                           je.company_id,
                           je.entity_number,
                           je.display_number,
                           je.status,
                           je.source_type,
                           je.source_id,
                           je.transaction_currency_code,
                           je.base_currency_code,
                           je.exchange_rate,
                           je.exchange_rate_date,
                           je.exchange_rate_source,
                           je.fx_rate_snapshot_id,
                           je.total_tx_debit,
                           je.total_tx_credit,
                           je.total_debit,
                           je.total_credit,
                           je.posted_at,
                           je.voided_at,
                           je.reversed_at,
                           je.created_by_user_id,
                           count(jel.id)::int as line_count,
                           coalesce(
                             mj.entry_date,
                             i.invoice_date,
                             cn.credit_note_date,
                             b.bill_date,
                             vc.vendor_credit_date,
                             rp.payment_date,
                             ca.application_date,
                             pb.payment_date,
                             vca.application_date
                           ) as entry_date
                         from journal_entries je
                         left join journal_entry_lines jel
                           on jel.company_id = je.company_id
                          and jel.journal_entry_id = je.id
                         left join manual_journal_documents mj
                           on mj.company_id = je.company_id
                          and mj.id = je.source_id
                          and je.source_type = 'manual_journal'
                         left join invoices i
                           on i.company_id = je.company_id
                          and i.id = je.source_id
                          and je.source_type = 'invoice'
                         left join credit_notes cn
                           on cn.company_id = je.company_id
                          and cn.id = je.source_id
                          and je.source_type = 'credit_note'
                         left join bills b
                           on b.company_id = je.company_id
                          and b.id = je.source_id
                          and je.source_type = 'bill'
                         left join vendor_credits vc
                           on vc.company_id = je.company_id
                          and vc.id = je.source_id
                          and je.source_type = 'vendor_credit'
                         left join receive_payments rp
                           on rp.company_id = je.company_id
                          and rp.id = je.source_id
                          and je.source_type = 'receive_payment'
                         left join credit_applications ca
                           on ca.company_id = je.company_id
                          and ca.id = je.source_id
                          and je.source_type = 'credit_application'
                         left join pay_bills pb
                           on pb.company_id = je.company_id
                          and pb.id = je.source_id
                          and je.source_type = 'pay_bill'
                         left join vendor_credit_applications vca
                           on vca.company_id = je.company_id
                          and vca.id = je.source_id
                          and je.source_type = 'vendor_credit_application'
                         where je.company_id = @company_id
                           and je.id = @journal_entry_id
                         group by
                           je.id,
                           je.company_id,
                           je.entity_number,
                           je.display_number,
                           je.status,
                           je.source_type,
                           je.source_id,
                           je.transaction_currency_code,
                           je.base_currency_code,
                           je.exchange_rate,
                           je.exchange_rate_date,
                           je.exchange_rate_source,
                           je.fx_rate_snapshot_id,
                           je.total_tx_debit,
                           je.total_tx_credit,
                           je.total_debit,
                           je.total_credit,
                           je.posted_at,
                           je.voided_at,
                           je.reversed_at,
                           je.created_by_user_id,
                           coalesce(
                             mj.entry_date,
                             i.invoice_date,
                             cn.credit_note_date,
                             b.bill_date,
                             vc.vendor_credit_date,
                             rp.payment_date,
                             ca.application_date,
                             pb.payment_date,
                             vca.application_date
                           )
                         limit 1;
                         """))
        {
            command.Parameters.AddWithValue("company_id", companyId.Value);
            command.Parameters.AddWithValue("journal_entry_id", journalEntryId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                review = new JournalEntryReview(
                    reader.GetGuid(reader.GetOrdinal("id")),
                    CompanyId.Parse(reader.GetString(reader.GetOrdinal("company_id"))),
                    reader.GetString(reader.GetOrdinal("entity_number")),
                    reader.GetString(reader.GetOrdinal("display_number")),
                    reader.GetString(reader.GetOrdinal("status")),
                    reader.GetString(reader.GetOrdinal("source_type")),
                    reader.GetGuid(reader.GetOrdinal("source_id")),
                    reader.GetString(reader.GetOrdinal("transaction_currency_code")),
                    reader.GetString(reader.GetOrdinal("base_currency_code")),
                    reader.GetDecimal(reader.GetOrdinal("exchange_rate")),
                    reader.GetFieldValue<DateOnly>(reader.GetOrdinal("exchange_rate_date")),
                    reader.GetString(reader.GetOrdinal("exchange_rate_source")),
                    reader.IsDBNull(reader.GetOrdinal("fx_rate_snapshot_id")) ? null : reader.GetGuid(reader.GetOrdinal("fx_rate_snapshot_id")),
                    reader.GetDecimal(reader.GetOrdinal("total_tx_debit")),
                    reader.GetDecimal(reader.GetOrdinal("total_tx_credit")),
                    reader.GetDecimal(reader.GetOrdinal("total_debit")),
                    reader.GetDecimal(reader.GetOrdinal("total_credit")),
                    reader.GetInt32(reader.GetOrdinal("line_count")),
                    reader.IsDBNull(reader.GetOrdinal("posted_at")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("posted_at")),
                    reader.IsDBNull(reader.GetOrdinal("voided_at")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("voided_at")),
                    reader.IsDBNull(reader.GetOrdinal("reversed_at")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("reversed_at")),
                    UserId.Parse(reader.GetString(reader.GetOrdinal("created_by_user_id"))),
                    Array.Empty<JournalEntryReviewLine>(),
                    // Edit-after-void flow reads this to carry the original's
                    // posting date into the correction JE. Null for source
                    // documents with no recognized date column.
                    reader.IsDBNull(reader.GetOrdinal("entry_date"))
                        ? null
                        : reader.GetFieldValue<DateOnly>(reader.GetOrdinal("entry_date")));
            }
        }

        if (review is null)
        {
            return null;
        }

        var lines = new List<JournalEntryReviewLine>();

        await using (var linesCommand = scope.CreateCommand(
                         """
                         select
                           jel.id,
                           jel.line_number,
                           jel.account_id,
                           a.code,
                           a.name,
                           a.root_type,
                           a.detail_type,
                           jel.description,
                           jel.tx_debit,
                           jel.tx_credit,
                           jel.debit,
                           jel.credit,
                           jel.tax_component_type,
                           jel.control_role,
                           jel.party_id,
                           jel.posting_role,
                           jel.source_line_number
                         from journal_entry_lines jel
                         inner join accounts a
                           on a.company_id = jel.company_id
                          and a.id = jel.account_id
                         where jel.company_id = @company_id
                           and jel.journal_entry_id = @journal_entry_id
                         order by jel.line_number asc;
                         """))
        {
            linesCommand.Parameters.AddWithValue("company_id", companyId.Value);
            linesCommand.Parameters.AddWithValue("journal_entry_id", journalEntryId);

            await using var reader = await linesCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lines.Add(new JournalEntryReviewLine(
                    reader.GetGuid(reader.GetOrdinal("id")),
                    reader.GetInt32(reader.GetOrdinal("line_number")),
                    reader.GetGuid(reader.GetOrdinal("account_id")),
                    reader.GetString(reader.GetOrdinal("code")),
                    reader.GetString(reader.GetOrdinal("name")),
                    reader.GetString(reader.GetOrdinal("root_type")),
                    reader.GetString(reader.GetOrdinal("detail_type")),
                    reader.IsDBNull(reader.GetOrdinal("description")) ? string.Empty : reader.GetString(reader.GetOrdinal("description")),
                    reader.GetDecimal(reader.GetOrdinal("tx_debit")),
                    reader.GetDecimal(reader.GetOrdinal("tx_credit")),
                    reader.GetDecimal(reader.GetOrdinal("debit")),
                    reader.GetDecimal(reader.GetOrdinal("credit")),
                    reader.IsDBNull(reader.GetOrdinal("tax_component_type")) ? null : reader.GetString(reader.GetOrdinal("tax_component_type")),
                    reader.IsDBNull(reader.GetOrdinal("control_role")) ? null : reader.GetString(reader.GetOrdinal("control_role")),
                    reader.IsDBNull(reader.GetOrdinal("party_id")) ? null : reader.GetGuid(reader.GetOrdinal("party_id")),
                    reader.IsDBNull(reader.GetOrdinal("posting_role")) ? null : reader.GetString(reader.GetOrdinal("posting_role")),
                    reader.IsDBNull(reader.GetOrdinal("source_line_number")) ? null : reader.GetInt32(reader.GetOrdinal("source_line_number"))));
            }
        }

        return review with
        {
            Lines = lines
        };
    }

    public async Task<JournalEntryReviewListItem?> FindBySourceAsync(
        CompanyId companyId,
        string sourceType,
        Guid sourceId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceType);

        await using var scope = await PostgresCommandScope.CreateAsync(
            _connections,
            _executionContextAccessor,
            cancellationToken);

        await using var command = scope.CreateCommand(
            """
            select
              p.id,
              p.company_id,
              p.entity_number,
              p.display_number,
              p.status,
              p.source_type,
              p.source_id,
              p.transaction_currency_code,
              p.base_currency_code,
              p.total_tx_debit,
              p.total_tx_credit,
              p.total_debit,
              p.total_credit,
              p.posted_at,
              p.voided_at,
              p.reversed_at,
              (select le.posting_date
                 from ledger_entries le
                where le.company_id = p.company_id
                  and le.journal_entry_id = p.id
                limit 1) as entry_date,
              (select count(*)::int
                 from journal_entry_lines jel
                where jel.company_id = p.company_id
                  and jel.journal_entry_id = p.id) as line_count,
              (select jel.description
                 from journal_entry_lines jel
                where jel.company_id = p.company_id
                  and jel.journal_entry_id = p.id
                  and coalesce(jel.description, '') <> ''
                order by jel.line_number
                limit 1) as memo
            from (
              select
                je.id,
                je.company_id,
                je.entity_number,
                je.display_number,
                je.status,
                je.source_type,
                je.source_id,
                je.transaction_currency_code,
                je.base_currency_code,
                je.total_tx_debit,
                je.total_tx_credit,
                je.total_debit,
                je.total_credit,
                je.posted_at,
                je.voided_at,
                je.reversed_at,
                je.created_at
              from journal_entries je
              where je.company_id = @company_id
                and je.source_type = @source_type
                and je.source_id = @source_id
              order by coalesce(je.posted_at, je.created_at) desc, je.display_number desc
              limit 1
            ) p
            order by coalesce(p.posted_at, p.created_at) desc, p.display_number desc;
            """);

        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("source_type", sourceType.Trim());
        command.Parameters.AddWithValue("source_id", sourceId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? MapListItem(reader)
            : null;
    }

    public async Task<JournalEntryRepeatDraft?> GetLastManualJournalAsync(
        CompanyId companyId,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(
            _connections,
            _executionContextAccessor,
            cancellationToken);

        string? displayNumber = null;
        string currencyCode = string.Empty;
        Guid journalEntryId = Guid.Empty;

        // Only genuine manual journals qualify: void compensation and
        // reversal compensation use distinct source_type values.
        await using (var command = scope.CreateCommand(
                         """
                         select je.id, je.display_number, je.transaction_currency_code
                         from journal_entries je
                         where je.company_id = @company_id
                           and je.source_type = 'manual_journal'
                           and je.status = 'posted'
                         order by coalesce(je.posted_at, je.created_at) desc, je.display_number desc
                         limit 1;
                         """))
        {
            command.Parameters.AddWithValue("company_id", companyId.Value);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                journalEntryId = reader.GetGuid(reader.GetOrdinal("id"));
                displayNumber = reader.GetString(reader.GetOrdinal("display_number"));
                currencyCode = reader.GetString(reader.GetOrdinal("transaction_currency_code"));
            }
        }

        if (journalEntryId == Guid.Empty)
        {
            return null;
        }

        var lines = new List<JournalEntryRepeatLine>();
        await using (var command = scope.CreateCommand(
                         """
                         select
                           jel.account_id,
                           a.code,
                           a.name,
                           jel.description,
                           jel.tx_debit,
                           jel.tx_credit
                         from journal_entry_lines jel
                         inner join accounts a
                           on a.company_id = jel.company_id
                          and a.id = jel.account_id
                         where jel.company_id = @company_id
                           and jel.journal_entry_id = @journal_entry_id
                         order by jel.line_number asc;
                         """))
        {
            command.Parameters.AddWithValue("company_id", companyId.Value);
            command.Parameters.AddWithValue("journal_entry_id", journalEntryId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lines.Add(new JournalEntryRepeatLine(
                    reader.GetGuid(reader.GetOrdinal("account_id")),
                    reader.GetString(reader.GetOrdinal("code")),
                    reader.GetString(reader.GetOrdinal("name")),
                    reader.IsDBNull(reader.GetOrdinal("description")) ? string.Empty : reader.GetString(reader.GetOrdinal("description")),
                    reader.GetDecimal(reader.GetOrdinal("tx_debit")),
                    reader.GetDecimal(reader.GetOrdinal("tx_credit"))));
            }
        }

        return lines.Count == 0
            ? null
            : new JournalEntryRepeatDraft(displayNumber ?? string.Empty, currencyCode, lines);
    }

    private static JournalEntryReviewListItem MapListItem(System.Data.Common.DbDataReader reader) =>
        new(
            reader.GetGuid(reader.GetOrdinal("id")),
            CompanyId.Parse(reader.GetString(reader.GetOrdinal("company_id"))),
            reader.GetString(reader.GetOrdinal("entity_number")),
            reader.GetString(reader.GetOrdinal("display_number")),
            reader.GetString(reader.GetOrdinal("status")),
            reader.GetString(reader.GetOrdinal("source_type")),
            reader.GetGuid(reader.GetOrdinal("source_id")),
            reader.GetString(reader.GetOrdinal("transaction_currency_code")),
            reader.GetString(reader.GetOrdinal("base_currency_code")),
            reader.GetDecimal(reader.GetOrdinal("total_tx_debit")),
            reader.GetDecimal(reader.GetOrdinal("total_tx_credit")),
            reader.GetDecimal(reader.GetOrdinal("total_debit")),
            reader.GetDecimal(reader.GetOrdinal("total_credit")),
            reader.GetInt32(reader.GetOrdinal("line_count")),
            reader.IsDBNull(reader.GetOrdinal("entry_date")) ? null : reader.GetFieldValue<DateOnly>(reader.GetOrdinal("entry_date")),
            reader.IsDBNull(reader.GetOrdinal("posted_at")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("posted_at")),
            reader.IsDBNull(reader.GetOrdinal("voided_at")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("voided_at")),
            reader.IsDBNull(reader.GetOrdinal("reversed_at")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("reversed_at")),
            reader.IsDBNull(reader.GetOrdinal("memo")) ? null : reader.GetString(reader.GetOrdinal("memo")));
}
