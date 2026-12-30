using System.Text.Json;
using Citus.Accounting.Application.CustomFields;
using Citus.Accounting.Application.Repositories;
using Citus.Accounting.Infrastructure.Persistence;
using Npgsql;
using SharedKernel.Identity;
using Xunit;

namespace Citus.Accounting.IntegrationTests;

/// <summary>
/// DB-backed checks for the P2.1 custom-field migration and PostgreSQL store.
/// Each test runs inside a throwaway schema that mirrors the real schema's
/// contract (companies / users keys, audit_logs columns) and applies the real
/// additive migration file twice. Skipped entirely when neither
/// CITUS_POSTGRESQL_INTEGRATION_TEST_DB nor CITUS_ACCOUNTING_DB is set.
/// </summary>
public sealed class CustomFieldsPersistenceIntegrationTests
{
    private const string MigrationFile = "2026-12-30-custom-fields.sql";
    private static readonly CompanyId CompanyA = CompanyId.FromOrdinal(11);
    private static readonly CompanyId CompanyB = CompanyId.FromOrdinal(12);
    private static readonly UserId Actor = UserId.FromOrdinal(13);

    [Fact]
    public async Task Migration_IsIdempotentAndEnablesForcedTenantRlsOnBothTables()
    {
        var connectionString = GetConnectionString();
        if (connectionString is null) return;

        var schema = NewSchemaName();
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, $"create schema {schema};");
        try
        {
            var scoped = WithSearchPath(connectionString, schema);
            await using var connection = new NpgsqlConnection(scoped);
            await connection.OpenAsync();

            await ExecuteAsync(connection, StubSchemaSql);
            var migration = ReadMigration(MigrationFile);
            await ExecuteAsync(connection, migration);
            // Second application must be a no-op (create if not exists / drop+create policy).
            await ExecuteAsync(connection, migration);

            var tableState = new Dictionary<string, (bool Rls, bool Force)>();
            await using (var command = new NpgsqlCommand(
                """
                select c.relname, c.relrowsecurity, c.relforcerowsecurity
                from pg_class c
                join pg_namespace n on n.oid = c.relnamespace
                where n.nspname = @schema
                  and c.relname in ('custom_field_definitions', 'custom_field_values');
                """,
                connection))
            {
                command.Parameters.AddWithValue("schema", schema);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    tableState[reader.GetString(0)] = (reader.GetBoolean(1), reader.GetBoolean(2));
                }
            }

            Assert.Equal(2, tableState.Count);
            Assert.True(tableState["custom_field_definitions"].Rls);
            Assert.True(tableState["custom_field_definitions"].Force);
            Assert.True(tableState["custom_field_values"].Rls);
            Assert.True(tableState["custom_field_values"].Force);

            await using (var policy = new NpgsqlCommand(
                """
                select count(*)
                from pg_policies p
                join pg_namespace n on n.nspname = p.schemaname
                where p.schemaname = @schema
                  and p.tablename in ('custom_field_definitions', 'custom_field_values')
                  and p.policyname = 'tenant_isolation';
                """,
                connection))
            {
                policy.Parameters.AddWithValue("schema", schema);
                Assert.Equal(2L, (long)(await policy.ExecuteScalarAsync())!);
            }

            // Check constraints mirror the validator rules.
            await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                "insert into custom_field_definitions (company_id, entity_name, field_key, label, field_type) values (@c, 'customers', 'ok_key', 'Ok', 'money');",
                ("c", CompanyA.Value)));
            await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                "insert into custom_field_definitions (company_id, entity_name, field_key, label, field_type) values (@c, 'customers', 'Bad-Key', 'Bad', 'text');",
                ("c", CompanyA.Value)));
        }
        finally
        {
            await ExecuteAsync(admin, $"drop schema if exists {schema} cascade;");
        }
    }

    [Fact]
    public async Task Store_DefinitionCrudMapsDuplicateKeysAndScopesToCompany()
    {
        var connectionString = GetConnectionString();
        if (connectionString is null) return;

        var schema = NewSchemaName();
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, $"create schema {schema};");
        try
        {
            var scoped = WithSearchPath(connectionString, schema);
            await PrepareAsync(scoped);
            var store = NewStore(scoped);

            var created = await store.CreateDefinitionAsync(
                CompanyA, TextDraft("loyalty_tier", "Loyalty tier", displayOrder: 3), Actor.Value, CancellationToken.None);
            Assert.NotEqual(Guid.Empty, created.Id);
            Assert.Equal("loyalty_tier", created.FieldKey);
            Assert.Equal(3, created.DisplayOrder);
            Assert.Equal(Actor.Value!.Trim(), created.CreatedByUserId);

            // Duplicate key within the same company + entity is rejected via 23505.
            await Assert.ThrowsAsync<CustomFieldDuplicateKeyException>(() => store.CreateDefinitionAsync(
                CompanyA, TextDraft("loyalty_tier", "Duplicate"), Actor.Value, CancellationToken.None));

            // Same key in another company is fine.
            var otherCompany = await store.CreateDefinitionAsync(
                CompanyB, TextDraft("loyalty_tier", "Other tenant"), Actor.Value, CancellationToken.None);
            Assert.Equal(CompanyB.Value!.Trim(), otherCompany.CompanyId);

            var listedA = await store.ListDefinitionsAsync(CompanyA, "customers", includeInactive: false, CancellationToken.None);
            Assert.Single(listedA);
            var listedB = await store.ListDefinitionsAsync(CompanyB, "customers", includeInactive: false, CancellationToken.None);
            Assert.Single(listedB);

            var updated = await store.UpdateDefinitionAsync(
                CompanyA,
                created.Id,
                TextDraft("loyalty_tier", "Tier label", displayOrder: 7) with
                {
                    Validation = new CustomFieldValidationRules { MaxLength = 500, Required = true },
                },
                Actor.Value,
                CancellationToken.None);
            Assert.NotNull(updated);
            Assert.Equal("Tier label", updated!.Label);
            Assert.Equal(7, updated.DisplayOrder);
            Assert.True(updated.Validation.Required);

            // Cross-company update is invisible.
            Assert.Null(await store.UpdateDefinitionAsync(
                CompanyB, created.Id, TextDraft("loyalty_tier", "Hijack"), Actor.Value, CancellationToken.None));

            var deactivated = await store.SetDefinitionActiveAsync(CompanyA, created.Id, false, Actor.Value, CancellationToken.None);
            Assert.NotNull(deactivated);
            Assert.False(deactivated!.IsActive);
            Assert.Empty(await store.ListDefinitionsAsync(CompanyA, "customers", includeInactive: false, CancellationToken.None));
            Assert.Single(await store.ListDefinitionsAsync(CompanyA, "customers", includeInactive: true, CancellationToken.None));

            // Cross-company delete sees nothing.
            Assert.Equal(
                CustomFieldDeleteOutcome.NotFound,
                await store.DeleteDefinitionAsync(CompanyB, created.Id, CancellationToken.None));

            Assert.Equal(
                CustomFieldDeleteOutcome.Deleted,
                await store.DeleteDefinitionAsync(CompanyA, created.Id, CancellationToken.None));
            Assert.Equal(
                CustomFieldDeleteOutcome.NotFound,
                await store.DeleteDefinitionAsync(CompanyA, created.Id, CancellationToken.None));
        }
        finally
        {
            await ExecuteAsync(admin, $"drop schema if exists {schema} cascade;");
        }
    }

    [Fact]
    public async Task Store_ValuesUpsertWritesRowAndFilteredAuditEntryAndBlocksInUseDelete()
    {
        var connectionString = GetConnectionString();
        if (connectionString is null) return;

        var schema = NewSchemaName();
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, $"create schema {schema};");
        try
        {
            var scoped = WithSearchPath(connectionString, schema);
            await PrepareAsync(scoped);
            var store = NewStore(scoped);
            var entityId = Guid.NewGuid();

            var tier = await store.CreateDefinitionAsync(
                CompanyA, TextDraft("tier", "Tier"), Actor.Value, CancellationToken.None);
            var unused = await store.CreateDefinitionAsync(
                CompanyA, TextDraft("unused_field", "Unused"), Actor.Value, CancellationToken.None);

            var empty = await store.GetValuesAsync(CompanyA, "customers", entityId, CancellationToken.None);
            Assert.Empty(empty.Values);
            Assert.Null(empty.UpdatedAt);

            var firstValues = new Dictionary<string, JsonElement>
            {
                ["tier"] = JsonSerializer.SerializeToElement("gold"),
            };
            var auditBefore = new Dictionary<string, JsonElement>();
            var auditAfter = firstValues;
            var first = await store.SaveValuesAsync(
                CompanyA, "customers", entityId, firstValues, auditBefore, auditAfter, Actor.Value, CancellationToken.None);
            Assert.Equal("gold", first.Values["tier"].GetString());
            Assert.Equal(Actor.Value!.Trim(), first.UpdatedByUserId);

            // Second write replaces the stored JSON object wholesale.
            var secondValues = new Dictionary<string, JsonElement>
            {
                ["tier"] = JsonSerializer.SerializeToElement("silver"),
            };
            var before = firstValues;
            await store.SaveValuesAsync(
                CompanyA, "customers", entityId, secondValues, before, secondValues, Actor.Value, CancellationToken.None);

            var reloaded = await store.GetValuesAsync(CompanyA, "customers", entityId, CancellationToken.None);
            Assert.Equal(["tier"], reloaded.Values.Keys.ToArray());
            Assert.Equal("silver", reloaded.Values["tier"].GetString());

            // Other company sees no values for the same entity id.
            Assert.Empty((await store.GetValuesAsync(CompanyB, "customers", entityId, CancellationToken.None)).Values);

            await using (var auditConnection = new NpgsqlConnection(scoped))
            {
                await auditConnection.OpenAsync();
                await using var audit = new NpgsqlCommand(
                    """
                    select actor_type, actor_id, entity_type, entity_id, action, payload::text
                    from audit_logs
                    where company_id = @company_id and action = 'custom_field_value.updated'
                    order by created_at asc, id asc;
                    """,
                    auditConnection);
                audit.Parameters.AddWithValue("company_id", CompanyA.Value);
                var rows = new List<(string ActorType, string ActorId, string EntityType, string EntityId, string Action, string Payload)>();
                await using (var reader = await audit.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        rows.Add((
                            reader.GetString(0),
                            reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                            reader.GetString(2),
                            reader.GetString(3),
                            reader.GetString(4),
                            reader.GetString(5)));
                    }
                }

                Assert.Equal(2, rows.Count);
                var latest = rows[^1];
                Assert.Equal("user", latest.ActorType);
                Assert.Equal(Actor.Value!.Trim(), latest.ActorId);
                Assert.Equal("custom_field_value", latest.EntityType);
                Assert.Equal(entityId.ToString("D"), latest.EntityId);
                Assert.Equal("custom_field_value.updated", latest.Action);

                using var payload = JsonDocument.Parse(latest.Payload);
                Assert.Equal("customers", payload.RootElement.GetProperty("entityName").GetString());
                Assert.Equal("gold", payload.RootElement.GetProperty("before").GetProperty("tier").GetString());
                Assert.Equal("silver", payload.RootElement.GetProperty("after").GetProperty("tier").GetString());
            }

            // Definition with values cannot be deleted; unused one can.
            Assert.Equal(
                CustomFieldDeleteOutcome.HasValues,
                await store.DeleteDefinitionAsync(CompanyA, tier.Id, CancellationToken.None));
            Assert.Equal(
                CustomFieldDeleteOutcome.Deleted,
                await store.DeleteDefinitionAsync(CompanyA, unused.Id, CancellationToken.None));
        }
        finally
        {
            await ExecuteAsync(admin, $"drop schema if exists {schema} cascade;");
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static PostgresCustomFieldStore NewStore(string connectionString) =>
        new(new PostgresConnectionFactory(connectionString), new PostgresExecutionContextAccessor());

    private static CustomFieldDefinitionDraft TextDraft(string key, string label, int displayOrder = 0) =>
        new(
            "customers",
            key,
            label,
            CustomFieldTypeNames.Text,
            Array.Empty<CustomFieldOption>(),
            new CustomFieldValidationRules { MaxLength = CustomFieldBounds.TextDefaultMaxLength },
            null,
            null,
            displayOrder,
            IsActive: true);

    private static string NewSchemaName() => $"citus_cf_it_{Guid.NewGuid():N}"[..24];

    private static string WithSearchPath(string connectionString, string schema) =>
        new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;

    private static async Task PrepareAsync(string schemaConnectionString)
    {
        await using var connection = new NpgsqlConnection(schemaConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, StubSchemaSql);
        await ExecuteAsync(
            connection,
            "insert into companies (id) values (@a), (@b);",
            ("a", CompanyA.Value),
            ("b", CompanyB.Value));
        await ExecuteAsync(connection, "insert into users (id) values (@actor);", ("actor", Actor.Value));
        await ExecuteAsync(connection, ReadMigration(MigrationFile));
    }

    private static string GetConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable("CITUS_POSTGRESQL_INTEGRATION_TEST_DB")
            ?? Environment.GetEnvironmentVariable("CITUS_ACCOUNTING_DB");
        return string.IsNullOrWhiteSpace(connectionString) ? null! : connectionString;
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

    private static string ReadMigration(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "deploy", "migrations", name);
            if (File.Exists(path)) return File.ReadAllText(path);
        }

        throw new FileNotFoundException($"Could not find migration {name}.");
    }

    // Mirrors the contract of the real tables the migration and store touch:
    // FK targets (companies, users) and the audit_logs columns (entity_id is text).
    private const string StubSchemaSql =
        """
        create table companies (id char(7) primary key);
        create table users (id char(7) primary key);
        create table audit_logs (
          id uuid primary key default gen_random_uuid(),
          company_id char(7) null,
          actor_type text not null,
          actor_id char(7) null,
          entity_type text not null,
          entity_id text not null,
          action text not null,
          payload jsonb not null default '{}'::jsonb,
          created_at timestamptz not null default now()
        );
        """;
}
