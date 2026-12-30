using Modules.Company.FeatureManagement;

namespace Infrastructure.PostgreSQL.Company;

/// <summary>
/// Disable gate for the Task module: any non-voided task row for the company
/// counts as business data and blocks the toggle. Column/table names mirror
/// the existing tasks schema (2026-05-19-task-module-and-permission-catalog).
/// </summary>
public sealed class TaskModuleDataProbe(PostgreSqlConnectionFactory connections) : IModuleDataProbe
{
    public string ModuleKey => "task";

    public async Task<bool> HasBusinessDataAsync(CompanyId companyId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);

        await using (var existsCommand = connection.CreateCommand())
        {
            existsCommand.CommandText = "select to_regclass('public.tasks') is not null;";
            var exists = await existsCommand.ExecuteScalarAsync(cancellationToken);
            if (exists is not true)
            {
                return false;
            }
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            select exists (
              select 1
              from tasks
              where company_id = @company_id
                and not is_voided
            );
            """;
        command.Parameters.AddWithValue("company_id", companyId.Value);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
}
