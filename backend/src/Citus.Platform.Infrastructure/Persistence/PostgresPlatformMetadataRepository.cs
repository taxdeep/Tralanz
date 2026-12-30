using System.Text.Json;
using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.Metadata;
using Citus.Platform.Core.Modules;
using Npgsql;

namespace Citus.Platform.Infrastructure.Persistence;

public sealed class PostgresPlatformMetadataRepository(
    PlatformPostgresConnectionFactory connectionFactory) : IPlatformMetadataRepository, IModuleManifestStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            create table if not exists platform_modules (
              id uuid primary key,
              module_key text not null unique,
              json jsonb not null,
              created_at timestamptz not null default now(),
              updated_at timestamptz not null default now()
            );

            create table if not exists platform_entities (
              id uuid primary key,
              entity_name text not null unique,
              module_key text not null,
              storage_table text not null,
              json jsonb not null,
              created_at timestamptz not null default now(),
              updated_at timestamptz not null default now()
            );

            create index if not exists idx_platform_entities_module_key
              on platform_entities (module_key);

            create index if not exists idx_platform_entities_storage_table
              on platform_entities (storage_table);
            """;

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpsertModuleAsync(PlatformModuleManifest moduleManifest, CancellationToken cancellationToken)
    {
        const string sql = """
            insert into platform_modules (
              id,
              module_key,
              json,
              created_at,
              updated_at
            )
            values (
              @id,
              @module_key,
              cast(@json as jsonb),
              now(),
              now()
            )
            on conflict (module_key) do update
            set json = excluded.json,
                updated_at = now();
            """;

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", moduleManifest.Id);
        command.Parameters.AddWithValue("module_key", moduleManifest.Key);
        command.Parameters.AddWithValue("json", Serialize(moduleManifest));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PlatformModuleManifest>> ListModulesAsync(CancellationToken cancellationToken)
    {
        // Legacy metadata rows carry a top-level "key"; manifest-node-only rows
        // (written by the ModuleManifestSynchronizer) do not and must not be
        // deserialized as legacy PlatformModuleManifest records.
        const string sql = """
            select json
            from platform_modules
            where json ? 'key'
            order by module_key;
            """;

        return await ReadListAsync(
            sql,
            reader => Deserialize<PlatformModuleManifest>(reader.GetString(0)),
            cancellationToken);
    }

    public async Task<ManifestNodeSyncResult> SyncManifestNodeAsync(
        ModuleManifestV1 manifest,
        bool allowDowngrade,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var serialized = Serialize(manifest);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        string? existingVersion = null;
        var identical = false;

        await using (var select = new NpgsqlCommand(
            """
            select json -> 'manifest' ->> 'version' as version,
                   coalesce((json -> 'manifest') = cast(@manifest as jsonb), false) as identical
            from platform_modules
            where module_key = @key
            for update;
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("key", manifest.Id);
            select.Parameters.AddWithValue("manifest", serialized);

            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                existingVersion = reader.IsDBNull(0) ? null : reader.GetString(0);
                identical = !reader.IsDBNull(1) && reader.GetBoolean(1);
            }
        }

        ManifestNodeOutcome outcome;

        if (existingVersion is null)
        {
            // Insert a new row with only the manifest node, or attach the node
            // to an existing legacy row without touching sibling JSON keys.
            await using var upsert = new NpgsqlCommand(
                """
                insert into platform_modules (id, module_key, json, created_at, updated_at)
                values (@id, @key, jsonb_build_object('manifest', cast(@manifest as jsonb)), now(), now())
                on conflict (module_key) do update
                set json = jsonb_set(platform_modules.json, '{manifest}', cast(@manifest as jsonb), true),
                    updated_at = now();
                """, connection, transaction);
            upsert.Parameters.AddWithValue("id", Guid.NewGuid());
            upsert.Parameters.AddWithValue("key", manifest.Id);
            upsert.Parameters.AddWithValue("manifest", serialized);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
            outcome = ManifestNodeOutcome.Inserted;
        }
        else
        {
            if (ModuleManifestVersion.TryParse(existingVersion, out var existing)
                && ModuleManifestVersion.TryParse(manifest.Version, out var incoming)
                && existing.CompareTo(incoming) > 0
                && !allowDowngrade)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new ModuleManifestDowngradeException(manifest.Id, existingVersion, manifest.Version);
            }

            if (identical && string.Equals(existingVersion, manifest.Version, StringComparison.Ordinal))
            {
                outcome = ManifestNodeOutcome.Unchanged;
            }
            else
            {
                await using var update = new NpgsqlCommand(
                    """
                    update platform_modules
                    set json = jsonb_set(json, '{manifest}', cast(@manifest as jsonb), true),
                        updated_at = now()
                    where module_key = @key;
                    """, connection, transaction);
                update.Parameters.AddWithValue("key", manifest.Id);
                update.Parameters.AddWithValue("manifest", serialized);
                await update.ExecuteNonQueryAsync(cancellationToken);
                outcome = ManifestNodeOutcome.Updated;
            }
        }

        await transaction.CommitAsync(cancellationToken);

        return new ManifestNodeSyncResult(
            manifest.Id,
            manifest.Version,
            existingVersion,
            outcome);
    }

    public async Task<IReadOnlyList<ModuleManifestNodeSummary>> ListManifestNodesAsync(
        CancellationToken cancellationToken)
    {
        const string sql = """
            select module_key,
                   json -> 'manifest' ->> 'version' as version,
                   json -> 'manifest' as manifest,
                   updated_at
            from platform_modules
            where json ? 'manifest'
            order by module_key;
            """;

        var results = new List<ModuleManifestNodeSummary>();
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            var moduleKey = reader.GetString(0);
            var version = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            ModuleManifestV1? manifest = null;
            if (!reader.IsDBNull(2))
            {
                try
                {
                    manifest = Deserialize<ModuleManifestV1>(reader.GetString(2));
                }
                catch (JsonException)
                {
                    manifest = null;
                }
            }

            var updatedAtUtc = DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(3), DateTimeKind.Utc);
            results.Add(new ModuleManifestNodeSummary(
                moduleKey,
                version,
                new DateTimeOffset(updatedAtUtc, TimeSpan.Zero),
                manifest));
        }

        return results;
    }

    public async Task UpsertEntityAsync(CoreEntityDefinition entityDefinition, CancellationToken cancellationToken)
    {
        const string sql = """
            insert into platform_entities (
              id,
              entity_name,
              module_key,
              storage_table,
              json,
              created_at,
              updated_at
            )
            values (
              @id,
              @entity_name,
              @module_key,
              @storage_table,
              cast(@json as jsonb),
              now(),
              now()
            )
            on conflict (entity_name) do update
            set module_key = excluded.module_key,
                storage_table = excluded.storage_table,
                json = excluded.json,
                updated_at = now();
            """;

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", entityDefinition.Id);
        command.Parameters.AddWithValue("entity_name", entityDefinition.Name);
        command.Parameters.AddWithValue("module_key", entityDefinition.ModuleKey);
        command.Parameters.AddWithValue("storage_table", entityDefinition.StorageTable);
        command.Parameters.AddWithValue("json", Serialize(entityDefinition));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<CoreEntityDefinition?> GetEntityAsync(string entityName, CancellationToken cancellationToken)
    {
        const string sql = """
            select json
            from platform_entities
            where entity_name = @entity_name
            limit 1;
            """;

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("entity_name", entityName);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return Deserialize<CoreEntityDefinition>(reader.GetString(0));
    }

    public async Task<IReadOnlyList<CoreEntityDefinition>> ListEntitiesAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            select json
            from platform_entities
            order by module_key, entity_name;
            """;

        return await ReadListAsync(
            sql,
            reader => Deserialize<CoreEntityDefinition>(reader.GetString(0)),
            cancellationToken);
    }

    private async Task<IReadOnlyList<T>> ReadListAsync<T>(
        string sql,
        Func<NpgsqlDataReader, T> map,
        CancellationToken cancellationToken)
    {
        var results = new List<T>();

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(map(reader));
        }

        return results;
    }

    private static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, JsonOptions);

    private static T Deserialize<T>(string value) =>
        JsonSerializer.Deserialize<T>(value, JsonOptions) ??
        throw new InvalidOperationException($"Unable to deserialize {typeof(T).Name} from platform metadata storage.");
}
