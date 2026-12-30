using Modules.Company.FeatureManagement;

namespace Infrastructure.PostgreSQL.Company;

/// <summary>
/// Reads the deploy-time <c>schema_migrations</c> tracker (name is the file
/// basename, e.g. <c>2026-05-19-task-module-and-permission-catalog.sql</c>).
/// When the tracking table has not been created yet the lookup returns
/// <c>null</c> so callers skip the migration gate instead of blocking.
/// </summary>
public sealed class PostgreSqlSchemaMigrationStatusReader(
    PostgreSqlConnectionFactory connections) : ISchemaMigrationStatusReader
{
    public async Task<IReadOnlyList<string>?> FindMissingAsync(
        IReadOnlyList<string> migrationFiles,
        CancellationToken cancellationToken)
    {
        if (migrationFiles.Count == 0)
        {
            return Array.Empty<string>();
        }

        await using var connection = await connections.OpenAsync(cancellationToken);

        await using (var existsCommand = connection.CreateCommand())
        {
            existsCommand.CommandText = "select to_regclass('public.schema_migrations') is not null;";
            var exists = await existsCommand.ExecuteScalarAsync(cancellationToken);
            if (exists is not true)
            {
                return null;
            }
        }

        var names = migrationFiles
            .Select(static path => Path.GetFileName(path))
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (names.Length == 0)
        {
            return Array.Empty<string>();
        }

        var applied = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "select name from schema_migrations where name = any(@names);";
            command.Parameters.AddWithValue("names", names);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                applied.Add(reader.GetString(0));
            }
        }

        return names.Where(name => !applied.Contains(name)).ToArray();
    }
}
