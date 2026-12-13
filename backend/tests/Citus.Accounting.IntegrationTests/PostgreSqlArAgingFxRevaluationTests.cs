using Citus.Accounting.Application.Queries;
using Citus.Accounting.Domain.Common;
using Citus.Accounting.Infrastructure.Persistence;
using Npgsql;
using Xunit;

namespace Citus.Accounting.IntegrationTests;

/// <summary>
/// R5 end-to-end: the AR/AP aging report must include the cumulative
/// unrealized-FX revaluation delta in its open base balance.
///
/// Before R5 the aging report derived open_amount_base as
/// (original_amount_base − applied_amount_base) — always the invoice-date
/// rate — while the general ledger (via the revaluation JE) had already
/// moved the open item's carrying amount to the period-end rate. The two
/// disagreed for any foreign-currency open item that had been remeasured.
///
/// Each test seeds a real schema, posts a revaluation batch line with a
/// signed unrealized_fx_amount, and asserts the aging report's
/// open_amount_base against a hand-computed accounting expectation.
///
/// Skipped automatically when no integration-test database is configured
/// (same convention as the other PostgreSql* tests).
/// </summary>
public sealed class PostgreSqlArAgingFxRevaluationTests
{
    private const string Cad = "CAD";
    private const string Usd = "USD";

    // Invoice: 100 USD at 1.30 => 130 CAD base, fully open.
    private const decimal InvoiceAmountTx = 100m;
    private const decimal InvoiceAmountBase = 130m;

    [Fact]
    public async Task ArAging_AddsCumulativeRevaluationDelta_ToOpenBaseBalance()
    {
        var connectionString = GetPostgreSqlConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        var schemaName = $"citus_r5_ar_{Guid.NewGuid():N}";
        await CreateSchemaAsync(connectionString, schemaName);
        try
        {
            var schemaConnectionString = BuildSchemaConnectionString(connectionString, schemaName);
            await SeedFoundationAsync(schemaConnectionString);

            var companyId = CompanyId.FromOrdinal(1);
            var customerId = Guid.NewGuid();
            var invoiceId = Guid.NewGuid();
            var openItemId = Guid.NewGuid();
            var asOf = new DateOnly(2026, 6, 30);

            await SeedCustomerAsync(schemaConnectionString, companyId, customerId);
            await SeedInvoiceAsync(schemaConnectionString, companyId, customerId, invoiceId, asOf);
            await SeedArOpenItemAsync(
                schemaConnectionString, companyId, customerId, openItemId, invoiceId, asOf);

            var repository = new PostgresAccountingReportRepository(
                new PostgresConnectionFactory(schemaConnectionString),
                new PostgresExecutionContextAccessor());

            // --- No revaluation yet: open base == original (130.00) ------
            var before = await repository.GetArAgingAsync(
                new GetArAgingQuery(companyId, asOf), CancellationToken.None);
            Assert.NotNull(before);
            var lineBefore = Assert.Single(before!.DetailRows);
            Assert.Equal(InvoiceAmountBase, lineBefore.OpenAmountBase);

            // --- Period-end revaluation: rate 1.30 -> 1.40 --------------
            // Revalued base = 140.00; carrying was 130.00; delta = +10.00
            // (an unrealized FX GAIN — the USD receivable is worth more CAD).
            await SeedRevaluationBatchAsync(
                schemaConnectionString, companyId, openItemId, asOf,
                batchKind: "period_end",
                appliedOn: asOf,
                carryingAmountBase: 130m,
                revaluedAmountBase: 140m,
                unrealizedFxAmount: 10m);

            var after = await repository.GetArAgingAsync(
                new GetArAgingQuery(companyId, asOf), CancellationToken.None);
            Assert.NotNull(after);
            var lineAfter = Assert.Single(after!.DetailRows);

            // Accounting expectation: 130.00 (original) + 10.00 (reval gain)
            // = 140.00. TX unchanged at 100.00 (customer still owes 100 USD).
            Assert.Equal(140m, lineAfter.OpenAmountBase);
            Assert.Equal(InvoiceAmountTx, lineAfter.OpenAmountTx);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [Fact]
    public async Task ArAging_NetsRevaluationReversalBackToOriginalBalance()
    {
        var connectionString = GetPostgreSqlConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        var schemaName = $"citus_r5_rev_{Guid.NewGuid():N}";
        await CreateSchemaAsync(connectionString, schemaName);
        try
        {
            var schemaConnectionString = BuildSchemaConnectionString(connectionString, schemaName);
            await SeedFoundationAsync(schemaConnectionString);

            var companyId = CompanyId.FromOrdinal(1);
            var customerId = Guid.NewGuid();
            var invoiceId = Guid.NewGuid();
            var openItemId = Guid.NewGuid();
            var asOf = new DateOnly(2026, 6, 30);

            await SeedCustomerAsync(schemaConnectionString, companyId, customerId);
            await SeedInvoiceAsync(schemaConnectionString, companyId, customerId, invoiceId, asOf);
            await SeedArOpenItemAsync(
                schemaConnectionString, companyId, customerId, openItemId, invoiceId, asOf);

            // Period-end reval: +10.00 gain.
            await SeedRevaluationBatchAsync(
                schemaConnectionString, companyId, openItemId, asOf,
                batchKind: "period_end", appliedOn: asOf,
                carryingAmountBase: 130m, revaluedAmountBase: 140m, unrealizedFxAmount: 10m);

            // Next-period unwind (reversal): −10.00, restoring carrying to 130.
            await SeedRevaluationBatchAsync(
                schemaConnectionString, companyId, openItemId, asOf,
                batchKind: "reversal", appliedOn: asOf,
                carryingAmountBase: 140m, revaluedAmountBase: 130m, unrealizedFxAmount: -10m);

            var repository = new PostgresAccountingReportRepository(
                new PostgresConnectionFactory(schemaConnectionString),
                new PostgresExecutionContextAccessor());

            var report = await repository.GetArAgingAsync(
                new GetArAgingQuery(companyId, asOf), CancellationToken.None);
            Assert.NotNull(report);
            var line = Assert.Single(report!.DetailRows);

            // +10.00 and −10.00 net to zero: back to the original 130.00.
            Assert.Equal(130m, line.OpenAmountBase);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [Fact]
    public async Task ArAging_IgnoresRevaluationAppliedAfterTheAsOfDate()
    {
        var connectionString = GetPostgreSqlConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        var schemaName = $"citus_r5_asof_{Guid.NewGuid():N}";
        await CreateSchemaAsync(connectionString, schemaName);
        try
        {
            var schemaConnectionString = BuildSchemaConnectionString(connectionString, schemaName);
            await SeedFoundationAsync(schemaConnectionString);

            var companyId = CompanyId.FromOrdinal(1);
            var customerId = Guid.NewGuid();
            var invoiceId = Guid.NewGuid();
            var openItemId = Guid.NewGuid();
            var asOf = new DateOnly(2026, 6, 30);

            await SeedCustomerAsync(schemaConnectionString, companyId, customerId);
            await SeedInvoiceAsync(schemaConnectionString, companyId, customerId, invoiceId, asOf);
            await SeedArOpenItemAsync(
                schemaConnectionString, companyId, customerId, openItemId, invoiceId, asOf);

            // Reval applied in JULY — one day after the June-30 as-of date.
            await SeedRevaluationBatchAsync(
                schemaConnectionString, companyId, openItemId, asOf,
                batchKind: "period_end", appliedOn: asOf.AddDays(1),
                carryingAmountBase: 130m, revaluedAmountBase: 140m, unrealizedFxAmount: 10m);

            var repository = new PostgresAccountingReportRepository(
                new PostgresConnectionFactory(schemaConnectionString),
                new PostgresExecutionContextAccessor());

            // As of 2026-06-30 the July revaluation does not exist yet:
            // the historical-time-point balance stays at 130.00. This is
            // the as-of-date semantics R5 must preserve (and why we did not
            // simply read the live open_amount_base column).
            var report = await repository.GetArAgingAsync(
                new GetArAgingQuery(companyId, asOf), CancellationToken.None);
            Assert.NotNull(report);
            var line = Assert.Single(report!.DetailRows);
            Assert.Equal(130m, line.OpenAmountBase);

            // Two days later it is included: 130.00 + 10.00 = 140.00.
            var later = await repository.GetArAgingAsync(
                new GetArAgingQuery(companyId, asOf.AddDays(1)), CancellationToken.None);
            Assert.NotNull(later);
            var laterLine = Assert.Single(later!.DetailRows);
            Assert.Equal(140m, laterLine.OpenAmountBase);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [Fact]
    public async Task ArAging_IgnoresRevaluationFromNonPostedBatches()
    {
        var connectionString = GetPostgreSqlConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        var schemaName = $"citus_r5_draft_{Guid.NewGuid():N}";
        await CreateSchemaAsync(connectionString, schemaName);
        try
        {
            var schemaConnectionString = BuildSchemaConnectionString(connectionString, schemaName);
            await SeedFoundationAsync(schemaConnectionString);

            var companyId = CompanyId.FromOrdinal(1);
            var customerId = Guid.NewGuid();
            var invoiceId = Guid.NewGuid();
            var openItemId = Guid.NewGuid();
            var asOf = new DateOnly(2026, 6, 30);

            await SeedCustomerAsync(schemaConnectionString, companyId, customerId);
            await SeedInvoiceAsync(schemaConnectionString, companyId, customerId, invoiceId, asOf);
            await SeedArOpenItemAsync(
                schemaConnectionString, companyId, customerId, openItemId, invoiceId, asOf);

            // A DRAFT revaluation batch: it has not been posted, so its
            // line must not affect the reported balance.
            await SeedRevaluationBatchAsync(
                schemaConnectionString, companyId, openItemId, asOf,
                batchKind: "period_end", appliedOn: asOf,
                carryingAmountBase: 130m, revaluedAmountBase: 140m, unrealizedFxAmount: 10m,
                batchStatus: "draft");

            var repository = new PostgresAccountingReportRepository(
                new PostgresConnectionFactory(schemaConnectionString),
                new PostgresExecutionContextAccessor());

            var report = await repository.GetArAgingAsync(
                new GetArAgingQuery(companyId, asOf), CancellationToken.None);
            Assert.NotNull(report);
            var line = Assert.Single(report!.DetailRows);
            Assert.Equal(130m, line.OpenAmountBase);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    // ------------------------------------------------------------------
    // Fixtures
    // ------------------------------------------------------------------

    private static async Task SeedFoundationAsync(string connectionString)
    {
        // Minimal table shapes — only the columns the aging query touches.
        const string sql =
            """
            create table companies (
                id char(7) primary key,
                base_currency_code char(3) not null,
                money_decimals smallint not null default 2
            );
            create table customers (
                id uuid primary key,
                company_id char(7) not null,
                entity_number char(10) not null,
                display_name text not null,
                is_active boolean not null default true
            );
            create table invoices (
                id uuid primary key,
                company_id char(7) not null,
                invoice_number text,
                customer_id uuid not null,
                invoice_date date,
                due_date date,
                posted_at timestamptz
            );
            create table credit_notes (
                id uuid primary key,
                company_id char(7) not null,
                credit_note_number text,
                credit_note_date date,
                posted_at timestamptz
            );
            create table ar_open_items (
                id uuid primary key,
                company_id char(7) not null,
                customer_id uuid not null,
                source_type text not null,
                source_id uuid not null,
                balance_side text not null,
                document_currency_code char(3) not null,
                base_currency_code char(3) not null,
                original_amount_tx numeric(20,6) not null,
                original_amount_base numeric(20,6) not null,
                open_amount_tx numeric(20,6) not null,
                open_amount_base numeric(20,6) not null,
                status text not null,
                due_date date,
                created_at timestamptz not null default now(),
                updated_at timestamptz not null default now()
            );
            create table receive_payments (
                id uuid primary key,
                company_id char(7) not null,
                payment_date date
            );
            create table credit_applications (
                id uuid primary key,
                company_id char(7) not null,
                application_date date
            );
            create table settlement_applications (
                id uuid primary key,
                company_id char(7) not null,
                source_type text not null,
                source_id uuid not null,
                target_open_item_type text not null,
                target_open_item_id uuid not null,
                applied_amount_tx numeric(20,6) not null,
                applied_amount_base numeric(20,6) not null
            );
            create table fx_revaluation_batches (
                id uuid primary key,
                company_id char(7) not null,
                status text not null,
                batch_kind text not null,
                revaluation_date date not null
            );
            create table fx_revaluation_batch_lines (
                id uuid primary key,
                company_id char(7) not null,
                fx_revaluation_batch_id uuid not null,
                line_number integer not null,
                target_open_item_type text not null,
                target_open_item_id uuid not null,
                carrying_amount_base numeric(20,6) not null,
                revalued_amount_base numeric(20,6) not null,
                unrealized_fx_amount numeric(20,6) not null,
                applied_at timestamptz
            );
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SeedCustomerAsync(
        string connectionString, CompanyId companyId, Guid customerId)
    {
        await ExecuteAsync(connectionString,
            """
            insert into companies (id, base_currency_code, money_decimals)
            values (@company_id, 'CAD', 2);
            insert into customers (id, company_id, entity_number, display_name, is_active)
            values (@customer_id, @company_id, 'CU000001', 'Acme USD Buyer', true);
            """,
            ("company_id", companyId.Value),
            ("customer_id", customerId));
    }

    private static async Task SeedInvoiceAsync(
        string connectionString, CompanyId companyId, Guid customerId, Guid invoiceId, DateOnly asOf)
    {
        await ExecuteAsync(connectionString,
            """
            insert into invoices (id, company_id, invoice_number, customer_id, invoice_date, due_date, posted_at)
            values (@invoice_id, @company_id, 'INV-0001', @customer_id, @invoice_date, @invoice_date, @posted_at);
            """,
            ("invoice_id", invoiceId),
            ("company_id", companyId.Value),
            ("customer_id", customerId),
            ("invoice_date", asOf.AddDays(-30)),
            ("posted_at", asOf.AddDays(-30).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)));
    }

    private static async Task SeedArOpenItemAsync(
        string connectionString, CompanyId companyId, Guid customerId, Guid openItemId, Guid invoiceId, DateOnly asOf)
    {
        await ExecuteAsync(connectionString,
            """
            insert into ar_open_items (
                id, company_id, customer_id, source_type, source_id, balance_side,
                document_currency_code, base_currency_code,
                original_amount_tx, original_amount_base, open_amount_tx, open_amount_base,
                status, due_date)
            values (
                @open_item_id, @company_id, @customer_id, 'invoice', @invoice_id, 'debit',
                'USD', 'CAD', @amount_tx, @amount_base, @amount_tx, @amount_base,
                'open', @due_date);
            """,
            ("open_item_id", openItemId),
            ("company_id", companyId.Value),
            ("customer_id", customerId),
            ("invoice_id", invoiceId),
            ("amount_tx", InvoiceAmountTx),
            ("amount_base", InvoiceAmountBase),
            ("due_date", asOf.AddDays(15)));
    }

    private static async Task SeedRevaluationBatchAsync(
        string connectionString,
        CompanyId companyId,
        Guid openItemId,
        DateOnly revaluationDate,
        string batchKind,
        DateOnly appliedOn,
        decimal carryingAmountBase,
        decimal revaluedAmountBase,
        decimal unrealizedFxAmount,
        string batchStatus = "posted")
    {
        var batchId = Guid.NewGuid();
        await ExecuteAsync(connectionString,
            """
            insert into fx_revaluation_batches (id, company_id, status, batch_kind, revaluation_date)
            values (@batch_id, @company_id, @status, @batch_kind, @revaluation_date);

            insert into fx_revaluation_batch_lines (
                id, company_id, fx_revaluation_batch_id, line_number,
                target_open_item_type, target_open_item_id,
                carrying_amount_base, revalued_amount_base, unrealized_fx_amount, applied_at)
            values (
                @line_id, @company_id, @batch_id, 1,
                'ar_open_item', @open_item_id,
                @carrying, @revalued, @unrealized, @applied_at);
            """,
            ("batch_id", batchId),
            ("line_id", Guid.NewGuid()),
            ("company_id", companyId.Value),
            ("status", batchStatus),
            ("batch_kind", batchKind),
            ("revaluation_date", revaluationDate),
            ("open_item_id", openItemId),
            ("carrying", carryingAmountBase),
            ("revalued", revaluedAmountBase),
            ("unrealized", unrealizedFxAmount),
            ("applied_at", appliedOn.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc)));
    }

    private static async Task ExecuteAsync(
        string connectionString, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        await command.ExecuteNonQueryAsync();
    }

    private static string? GetPostgreSqlConnectionString() =>
        Environment.GetEnvironmentVariable("CITUS_POSTGRESQL_INTEGRATION_TEST_DB") ??
        Environment.GetEnvironmentVariable("CITUS_ACCOUNTING_DB");

    private static async Task CreateSchemaAsync(string connectionString, string schemaName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"create schema {schemaName};";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DropSchemaAsync(string connectionString, string schemaName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"drop schema if exists {schemaName} cascade;";
        await command.ExecuteNonQueryAsync();
    }

    private static string BuildSchemaConnectionString(string connectionString, string schemaName)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            SearchPath = schemaName
        };
        return builder.ConnectionString;
    }
}
