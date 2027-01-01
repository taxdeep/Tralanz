using Citus.Accounting.Application.Integrity;
using Citus.Accounting.Application.Queries;
using Citus.Accounting.Application.Repositories;
using Citus.Accounting.Infrastructure.Persistence;
using Npgsql;

namespace Citus.Accounting.Infrastructure.Integrity;

/// <summary>
/// Runs the ledger integrity check and builds report fingerprints for every
/// company (or one). Report figures come from the same repository the app's
/// report pages use; the row-level ledger checks are read-only SQL.
/// </summary>
public sealed class LedgerIntegrityRunner
{
    private static readonly DateOnly Epoch = new(1900, 1, 1);

    private readonly PostgresConnectionFactory _connections;
    private readonly IAccountingReportRepository _reports;

    public LedgerIntegrityRunner(string connectionString)
    {
        _connections = new PostgresConnectionFactory(connectionString);
        _reports = new PostgresAccountingReportRepository(_connections, new PostgresExecutionContextAccessor());
    }

    public async Task<IReadOnlyList<string>> ListCompaniesAsync(string? onlyCompany, CancellationToken ct)
    {
        await using var connection = await _connections.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(
            "select id from companies where nullif(trim(base_currency_code), '') is not null and (@only is null or id = @only) order by id;",
            connection);
        command.Parameters.Add(new NpgsqlParameter("only", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)onlyCompany ?? DBNull.Value });
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetString(0).Trim());
        }

        return ids;
    }

    public async Task<CompanyReportSet> LoadReportsAsync(string companyId, DateOnly asOf, CancellationToken ct)
    {
        var id = SharedKernel.Identity.CompanyId.Parse(companyId);
        var yearStart = new DateOnly(asOf.Year, 1, 1);
        var priorStart = yearStart.AddYears(-1);
        var priorEnd = yearStart.AddDays(-1);

        return new CompanyReportSet(
            companyId,
            asOf,
            await _reports.GetTrialBalanceAsync(new GetTrialBalanceQuery(id, asOf, IncludeZeroBalanceAccounts: true), ct),
            await _reports.GetBalanceSheetAsync(new GetBalanceSheetQuery(id, asOf, IncludeZeroBalanceAccounts: true), ct),
            await _reports.GetIncomeStatementAsync(new GetIncomeStatementQuery(id, Epoch, asOf, IncludeZeroBalanceAccounts: true), ct),
            await _reports.GetIncomeStatementAsync(new GetIncomeStatementQuery(id, yearStart, asOf, IncludeZeroBalanceAccounts: true), ct),
            await _reports.GetIncomeStatementAsync(new GetIncomeStatementQuery(id, priorStart, priorEnd, IncludeZeroBalanceAccounts: true), ct),
            await _reports.GetIncomeStatementAsync(new GetIncomeStatementQuery(id, yearStart, asOf, IncludeZeroBalanceAccounts: true, Basis: AccountingBasis.Cash), ct),
            await _reports.GetArAgingAsync(new GetArAgingQuery(id, asOf), ct),
            await _reports.GetApAgingAsync(new GetApAgingQuery(id, asOf), ct),
            await _reports.GetJournalReportAsync(new GetJournalReportQuery(id, Epoch, asOf), ct));
    }

    public async Task<IReadOnlyList<IntegrityIssue>> CheckAsync(string companyId, DateOnly asOf, CancellationToken ct)
    {
        var issues = new List<IntegrityIssue>();
        issues.AddRange(ReportConsistencyRules.Evaluate(await LoadReportsAsync(companyId, asOf, ct)));
        issues.AddRange(await LedgerRowChecks.RunAsync(_connections, companyId, ct));
        return issues;
    }
}
