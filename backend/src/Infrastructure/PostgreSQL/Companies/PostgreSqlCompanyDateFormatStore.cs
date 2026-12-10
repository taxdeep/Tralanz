using Citus.Accounting.Application.Companies;
using Npgsql;
using SharedKernel.Identity;

namespace Infrastructure.PostgreSQL.Companies;

public sealed class PostgreSqlCompanyDateFormatStore(PostgreSqlConnectionFactory connections)
    : ICompanyDateFormatStore
{
    private const string YyyyMmDd = "yyyymmdd";
    private const string MmDdYyyy = "mmddyyyy";

    public async Task SetAsync(CompanyId companyId, string dateFormat, CancellationToken cancellationToken)
    {
        var normalized = Normalize(dateFormat);
        if (normalized is null)
        {
            throw new InvalidOperationException("Date format must be 'yyyymmdd' or 'mmddyyyy'.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            update companies
               set date_format = @date_format,
                   updated_at = now()
             where id = @company_id;
            """;
        command.Parameters.AddWithValue("date_format", normalized);
        command.Parameters.AddWithValue("company_id", companyId.Value);

        var rows = await command.ExecuteNonQueryAsync(cancellationToken);
        if (rows == 0)
        {
            throw new InvalidOperationException("The active company was not found.");
        }
    }

    public async Task<string> GetAsync(CompanyId companyId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "select date_format from companies where id = @company_id;";
        command.Parameters.AddWithValue("company_id", companyId.Value);
        var raw = await command.ExecuteScalarAsync(cancellationToken);
        return Normalize(raw as string) ?? YyyyMmDd;
    }

    private static string? Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        YyyyMmDd => YyyyMmDd,
        MmDdYyyy => MmDdYyyy,
        _ => null
    };
}
