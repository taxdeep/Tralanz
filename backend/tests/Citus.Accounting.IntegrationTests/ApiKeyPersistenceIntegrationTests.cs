using Citus.Platform.Core.ApiKeys;
using Citus.Platform.Infrastructure.Persistence;
using Npgsql;
using SharedKernel.Identity;
using Xunit;

namespace Citus.Accounting.IntegrationTests;

/// <summary>
/// DB-backed checks for the P2.3 API key migration and PostgreSQL store. Each
/// test runs inside a throwaway schema that mirrors the real FK targets
/// (companies / users) and audit_logs shape, applies the real additive
/// migration twice, then exercises the store. Skipped entirely when neither
/// CITUS_POSTGRESQL_INTEGRATION_TEST_DB nor CITUS_ACCOUNTING_DB is set.
/// </summary>
public sealed class ApiKeyPersistenceIntegrationTests
{
    private const string MigrationFile = "2026-12-30-phase2-api-keys.sql";
    private static readonly CompanyId CompanyA = CompanyId.FromOrdinal(21);
    private static readonly CompanyId CompanyB = CompanyId.FromOrdinal(22);
    private static readonly UserId Actor = UserId.FromOrdinal(23);

    [Fact]
    public async Task Migration_IsIdempotentEnablesForcedRlsAndCreatesConstraintsAndIndexes()
    {
        await WithSchemaAsync(async scoped =>
        {
            await using var connection = new NpgsqlConnection(scoped);
            await connection.OpenAsync();

            await using (var table = new NpgsqlCommand(
                """
                select c.relrowsecurity, c.relforcerowsecurity
                from pg_class c
                join pg_namespace n on n.oid = c.relnamespace
                where n.nspname = current_schema()
                  and c.relname = 'platform_api_keys';
                """,
                connection))
            await using (var reader = await table.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetBoolean(0));
                Assert.True(reader.GetBoolean(1));
            }

            await using (var policy = new NpgsqlCommand(
                """
                select count(*)
                from pg_policies
                where schemaname = current_schema()
                  and tablename = 'platform_api_keys'
                  and policyname = 'tenant_isolation';
                """,
                connection))
            {
                Assert.Equal(1L, (long)(await policy.ExecuteScalarAsync())!);
            }

            await using (var indexes = new NpgsqlCommand(
                """
                select count(distinct indexname)
                from pg_indexes
                where schemaname = current_schema()
                  and tablename = 'platform_api_keys'
                  and indexname in ('ix_platform_api_keys_company', 'platform_api_keys_key_hash_key');
                """,
                connection))
            {
                Assert.Equal(2L, (long)(await indexes.ExecuteScalarAsync())!);
            }

            // Blank names are rejected by the check constraint.
            var blankName = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                "insert into platform_api_keys (company_id, name, key_prefix, key_hash) values (@c, '   ', 'abcd1234', 'hash-1');",
                ("c", CompanyA.Value)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, blankName.SqlState);

            // key_hash is unique.
            await ExecuteAsync(
                connection,
                "insert into platform_api_keys (company_id, name, key_prefix, key_hash) values (@c, 'First', 'abcd1234', 'hash-dup');",
                ("c", CompanyA.Value));
            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                "insert into platform_api_keys (company_id, name, key_prefix, key_hash) values (@c, 'Second', 'abcd1234', 'hash-dup');",
                ("c", CompanyA.Value)));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

            // When the application role exists, the migration grants CRUD on the table.
            await using (var roleExists = new NpgsqlCommand(
                "select exists (select 1 from pg_roles where rolname = 'citus_app');",
                connection))
            {
                if ((bool)(await roleExists.ExecuteScalarAsync())!)
                {
                    await using var privileges = new NpgsqlCommand(
                        """
                        select has_table_privilege('citus_app', format('%I.%I', current_schema(), 'platform_api_keys'), 'select'),
                               has_table_privilege('citus_app', format('%I.%I', current_schema(), 'platform_api_keys'), 'insert'),
                               has_table_privilege('citus_app', format('%I.%I', current_schema(), 'platform_api_keys'), 'update'),
                               has_table_privilege('citus_app', format('%I.%I', current_schema(), 'platform_api_keys'), 'delete');
                        """,
                        connection);
                    await using var reader = await privileges.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.True(reader.GetBoolean(0));
                    Assert.True(reader.GetBoolean(1));
                    Assert.True(reader.GetBoolean(2));
                    Assert.True(reader.GetBoolean(3));
                }
            }
        });
    }

    [Fact]
    public async Task Store_PersistsOnlyHash_AuditsCreateAndRevoke_AndResolvesCompanyByHash()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = NewStore(scoped);
            var material = ApiKeyToken.Generate();
            var expiresAt = new DateTimeOffset(2027, 1, 30, 10, 0, 0, TimeSpan.Zero);

            var created = await store.CreateAsync(
                new PlatformApiKeyCreateRequest(
                    CompanyA.Value,
                    "Reporting export",
                    material.Prefix,
                    material.Hash,
                    new[] { ApiKeyScopes.CustomersRead, ApiKeyScopes.JobsRead },
                    Actor.Value,
                    expiresAt),
                CancellationToken.None);

            Assert.Equal(CompanyA.Value, created.CompanyId);
            Assert.Equal("Reporting export", created.Name);
            Assert.Equal(material.Prefix, created.KeyPrefix);
            Assert.Equal(new[] { ApiKeyScopes.CustomersRead, ApiKeyScopes.JobsRead }, created.Scopes);
            Assert.Equal(Actor.Value, created.CreatedByUserId);
            Assert.Equal(expiresAt, created.ExpiresAt);
            Assert.Null(created.LastUsedAt);
            Assert.Null(created.RevokedAt);

            // The plaintext token never reaches the database: only its hash and prefix.
            Assert.Equal(
                1L,
                await ScalarAsync(
                    scoped,
                    "select count(*) from platform_api_keys where id = @id and key_hash = @hash and key_prefix = @prefix;",
                    ("id", created.Id),
                    ("hash", ApiKeyToken.Hash(material.Token)),
                    ("prefix", material.Prefix)));
            Assert.Equal(
                0L,
                await ScalarAsync(
                    scoped,
                    "select count(*) from platform_api_keys where id = @id and (key_hash = @token or key_prefix = @token);",
                    ("id", created.Id),
                    ("token", material.Token)));

            var createAudit = await ReadAuditAsync(scoped, created.Id.ToString("D"), "api_key.created");
            var createRow = Assert.Single(createAudit);
            Assert.Equal("user", createRow.ActorType);
            Assert.Equal(Actor.Value, createRow.ActorId);
            Assert.Equal("api_key", createRow.EntityType);
            Assert.Contains("Reporting export", createRow.Payload);
            Assert.Contains(material.Prefix, createRow.Payload);
            Assert.DoesNotContain(material.Token, createRow.Payload, StringComparison.Ordinal);

            var auth = await store.FindByHashAsync(material.Hash, CancellationToken.None);
            Assert.NotNull(auth);
            Assert.Equal(created.Id, auth!.Key.Id);
            Assert.Equal(CompanyA.Value, auth.Key.CompanyId);
            Assert.Equal("Alpha Trading Inc", auth.CompanyName);
            Assert.Equal("ALP021", auth.CompanyCode);
            Assert.Equal("active", auth.CompanyStatus);
            Assert.Equal(ApiKeyValidation.Valid, ApiKeyValidationPolicy.ValidateKey(auth.Key, DateTimeOffset.UtcNow));

            Assert.Null(await store.FindByHashAsync(ApiKeyToken.Hash("trz_zzzzzzzz_nonexistentsecretvalue0000000000000"), CancellationToken.None));

            // Company isolation on management reads and revoke.
            Assert.Single(await store.ListAsync(CompanyA.Value, CancellationToken.None));
            Assert.Empty(await store.ListAsync(CompanyB.Value, CancellationToken.None));
            Assert.Null(await store.GetAsync(CompanyB.Value, created.Id, CancellationToken.None));
            Assert.NotNull(await store.GetAsync(CompanyA.Value, created.Id, CancellationToken.None));
            var crossTenantRevoke = await store.RevokeAsync(CompanyB.Value, created.Id, Actor.Value, CancellationToken.None);
            Assert.Equal(ApiKeyRevokeStatus.NotFound, crossTenantRevoke.Status);
            Assert.Null(crossTenantRevoke.Key);

            // Revoke transitions once and writes exactly one audit row.
            var revoked = await store.RevokeAsync(CompanyA.Value, created.Id, Actor.Value, CancellationToken.None);
            Assert.Equal(ApiKeyRevokeStatus.Revoked, revoked.Status);
            Assert.NotNull(revoked.Key!.RevokedAt);
            Assert.Equal(Actor.Value, revoked.Key.RevokedByUserId);

            var again = await store.RevokeAsync(CompanyA.Value, created.Id, Actor.Value, CancellationToken.None);
            Assert.Equal(ApiKeyRevokeStatus.AlreadyRevoked, again.Status);
            Assert.Equal(revoked.Key.RevokedAt, again.Key!.RevokedAt);
            Assert.Single(await ReadAuditAsync(scoped, created.Id.ToString("D"), "api_key.revoked"));

            // FindByHashAsync still returns revoked rows so callers apply the policy.
            var afterRevoke = await store.FindByHashAsync(material.Hash, CancellationToken.None);
            Assert.NotNull(afterRevoke);
            Assert.Equal(
                ApiKeyValidation.Revoked,
                ApiKeyValidationPolicy.ValidateKey(afterRevoke!.Key, DateTimeOffset.UtcNow));
        });
    }

    [Fact]
    public async Task TouchLastUsedAsync_UpdatesOnlyStaleUnrevokedKeys()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = NewStore(scoped);
            var material = ApiKeyToken.Generate();
            var created = await store.CreateAsync(
                new PlatformApiKeyCreateRequest(
                    CompanyA.Value,
                    "Telemetry key",
                    material.Prefix,
                    material.Hash,
                    Array.Empty<string>(),
                    Actor.Value,
                    null),
                CancellationToken.None);

            var t0 = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
            await store.TouchLastUsedAsync(created.Id, t0, CancellationToken.None);
            Assert.Equal(t0, (await store.GetAsync(CompanyA.Value, created.Id, CancellationToken.None))!.LastUsedAt);

            // Within 60 seconds the conditional update is a no-op.
            await store.TouchLastUsedAsync(created.Id, t0.AddSeconds(10), CancellationToken.None);
            Assert.Equal(t0, (await store.GetAsync(CompanyA.Value, created.Id, CancellationToken.None))!.LastUsedAt);

            // Past 60 seconds it advances.
            var t1 = t0.AddSeconds(61);
            await store.TouchLastUsedAsync(created.Id, t1, CancellationToken.None);
            Assert.Equal(t1, (await store.GetAsync(CompanyA.Value, created.Id, CancellationToken.None))!.LastUsedAt);

            // Revoked keys are never touched again.
            await store.RevokeAsync(CompanyA.Value, created.Id, Actor.Value, CancellationToken.None);
            await store.TouchLastUsedAsync(created.Id, t1.AddMinutes(5), CancellationToken.None);
            Assert.Equal(t1, (await store.GetAsync(CompanyA.Value, created.Id, CancellationToken.None))!.LastUsedAt);
        });
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static PostgresApiKeyStore NewStore(string connectionString) =>
        new(new PlatformPostgresConnectionFactory(connectionString));

    private static async Task WithSchemaAsync(Func<string, Task> body)
    {
        var connectionString = GetConnectionString();
        if (connectionString is null)
        {
            return;
        }

        var schema = NewSchemaName();
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, $"create schema {schema};");
        try
        {
            var scoped = WithSearchPath(connectionString, schema);
            await PrepareAsync(scoped);
            await body(scoped);
        }
        finally
        {
            await ExecuteAsync(admin, $"drop schema if exists {schema} cascade;");
        }
    }

    private static async Task PrepareAsync(string schemaConnectionString)
    {
        await using var connection = new NpgsqlConnection(schemaConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, StubSchemaSql);
        await ExecuteAsync(
            connection,
            """
            insert into companies (id, legal_name, entity_number, status)
            values (@a, 'Alpha Trading Inc', 'alp021', 'ACTIVE'),
                   (@b, 'Beta Trading Inc', 'bet022', 'SUSPENDED');
            """,
            ("a", CompanyA.Value),
            ("b", CompanyB.Value));
        await ExecuteAsync(connection, "insert into users (id) values (@actor);", ("actor", Actor.Value));
        var migration = ReadMigration(MigrationFile);
        // Two rounds: the second application must be a no-op.
        await ExecuteAsync(connection, migration);
        await ExecuteAsync(connection, migration);
    }

    private static async Task<long> ScalarAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<List<(string ActorType, string ActorId, string EntityType, string Payload)>> ReadAuditAsync(
        string schemaConnectionString,
        string entityId,
        string action)
    {
        await using var connection = new NpgsqlConnection(schemaConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            select actor_type, coalesce(actor_id, ''), entity_type, payload::text
            from audit_logs
            where entity_id = @entity_id and action = @action
            order by created_at asc, id asc;
            """,
            connection);
        command.Parameters.AddWithValue("entity_id", entityId);
        command.Parameters.AddWithValue("action", action);
        var rows = new List<(string ActorType, string ActorId, string EntityType, string Payload)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3)));
        }

        return rows;
    }

    private static string GetConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable("CITUS_POSTGRESQL_INTEGRATION_TEST_DB")
            ?? Environment.GetEnvironmentVariable("CITUS_ACCOUNTING_DB");
        return string.IsNullOrWhiteSpace(connectionString) ? null! : connectionString;
    }

    private static string NewSchemaName() => $"citus_ak_it_{Guid.NewGuid():N}"[..24];

    private static string WithSearchPath(string connectionString, string schema) =>
        new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;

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
    // FK targets (companies with legal_name/entity_number/status, users) and
    // audit_logs (entity_id is text).
    private const string StubSchemaSql =
        """
        create table companies (
          id char(7) primary key,
          legal_name text not null,
          entity_number text not null,
          status text not null
        );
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
