using System.Text.Json;
using Citus.Modules.Tasks.Application.ModuleManifests;
using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.ModuleManifests;
using Citus.Platform.Core.Modules;
using Citus.Platform.Infrastructure.Persistence;
using Infrastructure.PostgreSQL;
using Infrastructure.PostgreSQL.Company;
using Modules.Company.FeatureManagement;
using Modules.CompanyAccess.Memberships;
using Npgsql;
using SharedKernel.Identity;

namespace Tests.Platform;

/// <summary>
/// DB-backed checks for the P2.0 manifest node persistence, migration status
/// reader and Task data probe. Skipped unless
/// <c>CITUS_PLATFORM_INTEGRATION_TEST_DB</c> points at a dedicated scratch
/// database (the tests clean up only their own <c>it.sync.*</c> rows).
/// </summary>
public sealed class ManifestPersistenceIntegrationTests
{
    private const string EnvVar = "CITUS_PLATFORM_INTEGRATION_TEST_DB";
    private const string Migration = "deploy/migrations/2026-05-19-task-module-and-permission-catalog.sql";

    [SkippableFact]
    public async Task Sync_attaches_manifest_node_to_legacy_row_preserving_sibling_keys()
    {
        var connectionString = GetConnectionString();
        var repository = new PostgresPlatformMetadataRepository(new PlatformPostgresConnectionFactory(connectionString));
        var moduleKey = $"it.sync.legacy{Environment.ProcessId}";

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await CleanupAsync(connection, moduleKey);
        try
        {
            await ExecuteAsync(
                connection,
                """
                insert into platform_modules (id, module_key, json)
                values (
                  @id,
                  @key,
                  jsonb_build_object(
                    'id', '11111111-1111-1111-1111-111111111111',
                    'key', @key,
                    'name', 'Legacy row',
                    'routePrefix', '/it',
                    'capabilities', jsonb_build_array('a')))
                """,
                ("id", Guid.Parse("11111111-1111-1111-1111-111111111111")),
                ("key", moduleKey));

            var result = await repository.SyncManifestNodeAsync(Manifest(moduleKey, "1.0.0"), allowDowngrade: false, CancellationToken.None);

            Assert.Equal(ManifestNodeOutcome.Inserted, result.Outcome);
            Assert.Null(result.PreviousVersion);

            var json = await ScalarAsync(connection, "select json::text from platform_modules where module_key = @key", moduleKey);
            using var document = JsonDocument.Parse(json!);
            Assert.Equal("Legacy row", document.RootElement.GetProperty("name").GetString());
            Assert.Equal("/it", document.RootElement.GetProperty("routePrefix").GetString());
            Assert.Equal(moduleKey, document.RootElement.GetProperty("manifest").GetProperty("id").GetString());
            Assert.Equal("1.0.0", document.RootElement.GetProperty("manifest").GetProperty("version").GetString());

            var legacyModules = await repository.ListModulesAsync(CancellationToken.None);
            Assert.Contains(legacyModules, module => module.Key == moduleKey);

            var nodes = await repository.ListManifestNodesAsync(CancellationToken.None);
            var node = Assert.Single(nodes, n => n.ModuleKey == moduleKey);
            Assert.Equal("1.0.0", node.Version);
            Assert.Equal(moduleKey, node.Manifest?.Id);
        }
        finally
        {
            await CleanupAsync(connection, moduleKey);
        }
    }

    [SkippableFact]
    public async Task Sync_is_idempotent_updates_on_version_bump_and_refuses_downgrade()
    {
        var connectionString = GetConnectionString();
        var repository = new PostgresPlatformMetadataRepository(new PlatformPostgresConnectionFactory(connectionString));
        var moduleKey = $"it.sync.fresh{Environment.ProcessId}";

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await CleanupAsync(connection, moduleKey);
        try
        {
            var inserted = await repository.SyncManifestNodeAsync(Manifest(moduleKey, "1.0.0"), false, CancellationToken.None);
            Assert.Equal(ManifestNodeOutcome.Inserted, inserted.Outcome);
            var updatedAtAfterInsert = await ScalarAsync(connection, "select updated_at::text from platform_modules where module_key = @key", moduleKey);

            var unchanged = await repository.SyncManifestNodeAsync(Manifest(moduleKey, "1.0.0"), false, CancellationToken.None);
            Assert.Equal(ManifestNodeOutcome.Unchanged, unchanged.Outcome);
            Assert.Equal("1.0.0", unchanged.PreviousVersion);
            Assert.Equal(
                updatedAtAfterInsert,
                await ScalarAsync(connection, "select updated_at::text from platform_modules where module_key = @key", moduleKey));

            var bumped = await repository.SyncManifestNodeAsync(Manifest(moduleKey, "1.1.0"), false, CancellationToken.None);
            Assert.Equal(ManifestNodeOutcome.Updated, bumped.Outcome);
            Assert.Equal("1.0.0", bumped.PreviousVersion);

            var refused = await Assert.ThrowsAsync<ModuleManifestDowngradeException>(
                () => repository.SyncManifestNodeAsync(Manifest(moduleKey, "0.9.0"), allowDowngrade: false, CancellationToken.None));
            Assert.Equal(moduleKey, refused.ModuleKey);
            Assert.Equal("1.1.0", refused.ExistingVersion);
            Assert.Equal("0.9.0", refused.IncomingVersion);
            Assert.Equal(
                "1.1.0",
                await ScalarAsync(connection, "select json->'manifest'->>'version' from platform_modules where module_key = @key", moduleKey));

            var forced = await repository.SyncManifestNodeAsync(Manifest(moduleKey, "0.9.0"), allowDowngrade: true, CancellationToken.None);
            Assert.Equal(ManifestNodeOutcome.Updated, forced.Outcome);
            Assert.Equal(
                "0.9.0",
                await ScalarAsync(connection, "select json->'manifest'->>'version' from platform_modules where module_key = @key", moduleKey));

            // Manifest-only rows must not leak into the legacy module listing.
            var legacyModules = await repository.ListModulesAsync(CancellationToken.None);
            Assert.DoesNotContain(legacyModules, module => module.Key == moduleKey);
        }
        finally
        {
            await CleanupAsync(connection, moduleKey);
        }
    }

    [SkippableFact]
    public async Task Migration_reader_and_task_probe_answer_against_live_schema()
    {
        var connectionString = GetConnectionString();
        var reader = new PostgreSqlSchemaMigrationStatusReader(new PostgreSqlConnectionFactory(connectionString));

        var applied = await reader.FindMissingAsync([Migration], CancellationToken.None);
        Assert.NotNull(applied);
        Assert.Empty(applied!);

        var mixed = await reader.FindMissingAsync(
            [Migration, "deploy/migrations/2099-01-01-not-applied.sql"],
            CancellationToken.None);
        Assert.Equal(["2099-01-01-not-applied.sql"], mixed);

        Assert.Empty((await reader.FindMissingAsync([], CancellationToken.None))!);

        var probe = new TaskModuleDataProbe(new PostgreSqlConnectionFactory(connectionString));
        Assert.Equal("task", probe.ModuleKey);
        var unusedCompany = CompanyId.FromOrdinal(CompanyId.MaxOrdinal);
        Assert.False(await probe.HasBusinessDataAsync(unusedCompany, CancellationToken.None));
    }

    [SkippableFact]
    public async Task Task_module_toggle_round_trips_through_manifest_catalog_and_real_store()
    {
        var connectionString = GetConnectionString();
        var connections = new PostgreSqlConnectionFactory(connectionString);

        string? companyRaw;
        string? userRaw;
        bool? originalEnabled;
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await EnableBypassAsync(connection);
            companyRaw = await QueryScalarAsync(connection, "select id from companies order by id limit 1");
            userRaw = await QueryScalarAsync(connection, "select id from users order by id limit 1");
            Skip.If(string.IsNullOrWhiteSpace(companyRaw), "Scratch database has no company row.");
            Skip.If(string.IsNullOrWhiteSpace(userRaw), "Scratch database has no user row.");
            originalEnabled = await QueryScalarAsync(
                connection,
                "select enabled::text from company_module_flags where company_id = @company_id and module_key = 'task'",
                ("company_id", companyRaw!)) is { } raw
                ? bool.Parse(raw)
                : null;
        }

        var companyId = CompanyId.Parse(companyRaw!);
        var userId = UserId.Parse(userRaw!);

        var registry = new ModuleRegistry(
            [
                new CorePlatformModuleManifest(),
                new CoreCompanyModuleManifest(),
                new CoreJobsModuleManifest(),
                new CoreExtensionModuleManifest(),
                new TaskModuleManifest(),
            ],
            new ModuleManifestValidationOptions
            {
                KnownPermissions = CompanyMembershipPermissionCatalog.KnownTokens.ToHashSet(StringComparer.Ordinal),
            });
        var catalog = new ManifestCompanyModuleCatalog(registry);
        var store = new PostgreSqlCompanyModuleFlagStore(connections, catalog);
        var workflow = new CompanyModuleFlagWorkflow(
            store,
            catalog,
            new PostgreSqlSchemaMigrationStatusReader(connections),
            [new TaskModuleDataProbe(connections)],
            static () => DateTimeOffset.UtcNow);

        try
        {
            var listed = await workflow.ListAsync(companyId, CancellationToken.None);
            var taskRow = Assert.Single(listed);
            Assert.Equal("task", taskRow.ModuleKey);
            Assert.Equal("Task", taskRow.DisplayName);
            Assert.Equal(["core.company", "core.platform"], taskRow.DependsOn.ToArray());

            var enableResult = await workflow.SetEnabledFromSysAdminAsync(
                companyId,
                "  TASK  ",
                enabled: true,
                reason: "p2.0 isolated verification",
                sysAdminAccountId: null,
                CancellationToken.None);
            Assert.True(enableResult.Flag.Enabled);
            Assert.Equal("task", enableResult.Flag.ModuleKey);
            Assert.Equal(["core.company", "core.platform"], enableResult.Flag.DependsOn.ToArray());
            Assert.Equal(originalEnabled != true, enableResult.Changed);
            Assert.True(await workflow.IsEnabledAsync(companyId, "task", CancellationToken.None));

            var disableResult = await workflow.SetEnabledFromOwnerAsync(
                companyId,
                "task",
                enabled: false,
                reason: "p2.0 isolated verification",
                actorUserId: userId,
                CancellationToken.None);
            Assert.False(disableResult.Flag.Enabled);
            Assert.True(disableResult.Changed);
            Assert.False(await workflow.IsEnabledAsync(companyId, "task", CancellationToken.None));
            Assert.Equal(userId, disableResult.Flag.UpdatedByUserId);

            await using var verifyConnection = new NpgsqlConnection(connectionString);
            await verifyConnection.OpenAsync();
            await EnableBypassAsync(verifyConnection);
            var persisted = await QueryScalarAsync(
                verifyConnection,
                "select enabled::text from company_module_flags where company_id = @company_id and module_key = 'task'",
                ("company_id", companyRaw!));
            Assert.Equal("false", persisted);
        }
        finally
        {
            // Restore the clone's original flag row (null = no explicit row).
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await EnableBypassAsync(connection);
            if (originalEnabled is null)
            {
                await ExecuteAsync(
                    connection,
                    "delete from company_module_flags where company_id = @company_id and module_key = 'task'",
                    ("company_id", companyRaw!));
            }
            else
            {
                await ExecuteAsync(
                    connection,
                    "update company_module_flags set enabled = @enabled where company_id = @company_id and module_key = 'task'",
                    ("company_id", companyRaw!),
                    ("enabled", originalEnabled.Value));
            }
        }
    }

    private static async Task EnableBypassAsync(NpgsqlConnection connection) =>
        await ExecuteAsync(connection, "select set_config('app.bypass_company_filter', 'true', false)");

    private static string GetConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable(EnvVar);
        Skip.If(
            string.IsNullOrWhiteSpace(connectionString),
            $"DB-backed test skipped: set {EnvVar} to a dedicated scratch database to run it.");
        return connectionString!;
    }

    private static ModuleManifestV1 Manifest(string id, string version) => new()
    {
        SchemaVersion = ModuleManifestV1.CurrentSchemaVersion,
        Id = id,
        Name = "Sync probe",
        Description = "Integration probe manifest.",
        Category = "platform",
        Version = version,
        Display = new ModuleDisplay { Title = "Sync probe", NavSection = "settings" },
        DependsOn = [],
        Activation = new ModuleActivation
        {
            Mode = ModuleManifestVocabulary.ActivationAlwaysOn,
            DefaultEnabled = true,
            TogglePermission = null,
        },
        Schema = new ModuleSchema { Migrations = [] },
        Permissions = [],
        Entities = [],
        NavContributions = [],
        PostingContract = ModuleManifestV1.PostingContractNone,
        ExtensionPoints = [],
        UninstallPolicy = ModuleManifestVocabulary.UninstallMetadataOnly,
    };

    private static async Task CleanupAsync(NpgsqlConnection connection, string moduleKey)
    {
        await ExecuteAsync(connection, "delete from platform_modules where module_key = @key", ("key", moduleKey));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ScalarAsync(NpgsqlConnection connection, string sql, string key)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("key", key);
        return await command.ExecuteScalarAsync() as string;
    }

    private static async Task<string?> QueryScalarAsync(
        NpgsqlConnection connection,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var raw = await command.ExecuteScalarAsync();
        return raw is null or DBNull ? null : Convert.ToString(raw);
    }
}
