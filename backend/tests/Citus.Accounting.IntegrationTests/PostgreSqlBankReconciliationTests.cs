using Citus.Accounting.Application.Reconciliation;
using Infrastructure.PostgreSQL;
using Infrastructure.PostgreSQL.Banking;
using Npgsql;
using Xunit;

namespace Citus.Accounting.IntegrationTests;

public sealed class PostgreSqlBankReconciliationTests
{
    [Fact]
    public async Task CompleteAsync_WithLifecycleSchema_PersistsAuditSnapshotAndLedgerLocks()
    {
        var connectionString = Environment.GetEnvironmentVariable("CITUS_POSTGRESQL_INTEGRATION_TEST_DB")
            ?? Environment.GetEnvironmentVariable("CITUS_ACCOUNTING_DB");
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        var schemaName = $"citus_bank_recon_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, $"create schema {schemaName};");
        try
        {
            var schemaConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
            {
                SearchPath = schemaName,
            }.ConnectionString;
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await ExecuteAsync(connection, FoundationSql);
            await ExecuteAsync(connection, ReadMigration("2026-05-12-bank-reconciliation.sql"));
            await ExecuteAsync(connection, ReadMigration("2026-05-24-reconcile-r1-schema.sql"));

            var companyId = CompanyId.FromOrdinal(1);
            var userId = UserId.FromOrdinal(1);
            var accountId = Guid.NewGuid();
            await using (var seed = connection.CreateCommand())
            {
                seed.CommandText =
                    """
                    insert into companies values (@company_id, 2);
                    insert into users values (@user_id);
                    insert into currency_catalog values ('CAD');
                    insert into accounts values (@account_id, @company_id, '10100', 'MANULIFE', 'asset', 'bank', true);
                    insert into journal_entries
                    select gen_random_uuid(), @company_id, 'JE-000001', 'manual_journal', gen_random_uuid(), 'posted';
                    insert into journal_entry_lines
                    select gen_random_uuid(), @company_id, 'Interest' from generate_series(1, 2);
                    insert into ledger_entries (
                        id, company_id, account_id, journal_entry_id, journal_entry_line_id,
                        posting_date, transaction_currency_code, tx_debit, tx_credit, debit, credit
                    )
                    select gen_random_uuid(), @company_id, @account_id, je.id, jel.id,
                        date '2025-05-31', 'CAD', amounts.amount, 0, amounts.amount, 0
                    from journal_entries je
                    cross join (select id, row_number() over (order by id) as n from journal_entry_lines) jel
                    join (values (1, 1500.00), (2, 1.43)) amounts(n, amount) on amounts.n = jel.n;
                    """;
                seed.Parameters.AddWithValue("company_id", companyId.Value);
                seed.Parameters.AddWithValue("user_id", userId.Value);
                seed.Parameters.AddWithValue("account_id", accountId);
                await seed.ExecuteNonQueryAsync();
            }

            var store = new PostgreSqlBankReconciliationStore(new PostgreSqlConnectionFactory(schemaConnectionString));
            var date = new DateOnly(2025, 5, 31);
            var entries = await store.ListUnreconciledLedgerEntriesAsync(companyId, accountId, date, CancellationToken.None);
            Assert.Equal(2, entries.Count);
            var input = new BankReconciliationCompleteInput(
                accountId, date, 0m, 1501.43m, entries.Select(e => e.LedgerEntryId).ToArray(), null);

            var completed = await store.CompleteAsync(companyId, userId, input, CancellationToken.None);

            Assert.Equal(2, completed.LineCount);
            Assert.Equal(1501.43m, completed.CalculatedEndingBalance);
            Assert.Equal(0m, completed.Difference);
            await using (var audit = connection.CreateCommand())
            {
                audit.CommandText =
                    """
                    select status, created_by_user_id, completed_by_user_id,
                           created_at = completed_at and last_modified_at = completed_at,
                           (select count(*) from bank_reconciliation_lines where reconciliation_id = br.id),
                           (select count(*) from ledger_entries where reconciliation_id = br.id and reconciliation_draft_id is null)
                    from bank_reconciliations br where id = @id;
                    """;
                audit.Parameters.AddWithValue("id", completed.ReconciliationId);
                await using var reader = await audit.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("completed", reader.GetString(0));
                Assert.Equal(userId.Value, reader.GetString(1));
                Assert.Equal(userId.Value, reader.GetString(2));
                Assert.True(reader.GetBoolean(3));
                Assert.Equal(2, reader.GetInt64(4));
                Assert.Equal(2, reader.GetInt64(5));
            }
            Assert.Empty(await store.ListUnreconciledLedgerEntriesAsync(companyId, accountId, date, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.CompleteAsync(companyId, userId, input, CancellationToken.None));
        }
        finally
        {
            await ExecuteAsync(admin, $"drop schema {schemaName} cascade;");
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static string ReadMigration(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "deploy", "migrations", name);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException($"Could not find reconciliation migration {name}.");
    }

    private const string FoundationSql =
        """
        create table companies (id char(7) primary key, money_decimals integer not null);
        create table users (id char(7) primary key);
        create table currency_catalog (code char(3) primary key);
        create table accounts (
            id uuid primary key, company_id char(7), code text, name text,
            root_type text, detail_type text, is_active boolean
        );
        create table journal_entries (
            id uuid primary key, company_id char(7), display_number text,
            source_type text, source_id uuid, status text
        );
        create table journal_entry_lines (id uuid primary key, company_id char(7), description text);
        create table ledger_entries (
            id uuid primary key, company_id char(7), account_id uuid,
            journal_entry_id uuid, journal_entry_line_id uuid, posting_date date,
            transaction_currency_code char(3), tx_debit numeric, tx_credit numeric,
            debit numeric, credit numeric, created_at timestamptz default now()
        );
        """;
}
