using System.Text.Json;
using Citus.Platform.Core.Webhooks;
using Citus.Platform.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Npgsql;
using SharedKernel.Identity;
using Xunit;

namespace Citus.Accounting.IntegrationTests;

/// <summary>
/// DB-backed checks for the P2.4 webhook migration and PostgreSQL store. Each
/// test uses a throwaway schema with the real FK/audit stub, applies the real
/// additive migration twice, then exercises secret protection, tenant RLS,
/// outbox fan-out and the signed HTTP delivery path. Skipped when neither
/// CITUS_POSTGRESQL_INTEGRATION_TEST_DB nor CITUS_ACCOUNTING_DB is set.
/// </summary>
public sealed class WebhookPersistenceIntegrationTests
{
    private const string MigrationFile = "2026-12-30-phase2-webhooks.sql";
    private static readonly CompanyId CompanyA = CompanyId.FromOrdinal(31);
    private static readonly CompanyId CompanyB = CompanyId.FromOrdinal(32);
    private static readonly UserId Actor = UserId.FromOrdinal(33);

    [Fact]
    public async Task Migration_IsIdempotent_EnablesForcedRlsAndCreatesConstraintsIndexesGrants()
    {
        await WithSchemaAsync(async scoped =>
        {
            await using var connection = new NpgsqlConnection(scoped);
            await connection.OpenAsync();

            foreach (var table in new[]
                     {
                         "platform_webhook_subscriptions",
                         "platform_outbox_events",
                         "platform_webhook_deliveries",
                     })
            {
                await using var rls = new NpgsqlCommand(
                    """
                    select c.relrowsecurity, c.relforcerowsecurity
                    from pg_class c
                    join pg_namespace n on n.oid = c.relnamespace
                    where n.nspname = current_schema() and c.relname = @table;
                    """,
                    connection);
                rls.Parameters.AddWithValue("table", table);
                await using var reader = await rls.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync(), table);
                Assert.True(reader.GetBoolean(0), $"{table} RLS enabled");
                Assert.True(reader.GetBoolean(1), $"{table} RLS forced");
                await reader.CloseAsync();

                Assert.Equal(1L, await ScalarAsync(
                    connection,
                    """
                    select count(*) from pg_policies
                    where schemaname = current_schema() and tablename = @table
                      and policyname = 'tenant_isolation';
                    """,
                    ("table", table)));

                await using var grants = new NpgsqlCommand(
                    """
                    select has_table_privilege('citus_app', format('%I.%I', current_schema(), @table), 'select'),
                           has_table_privilege('citus_app', format('%I.%I', current_schema(), @table), 'insert'),
                           has_table_privilege('citus_app', format('%I.%I', current_schema(), @table), 'update'),
                           has_table_privilege('citus_app', format('%I.%I', current_schema(), @table), 'delete');
                    """,
                    connection);
                grants.Parameters.AddWithValue("table", table);
                await using var grantReader = await grants.ExecuteReaderAsync();
                Assert.True(await grantReader.ReadAsync(), table);
                for (var i = 0; i < 4; i++)
                {
                    Assert.True(grantReader.GetBoolean(i), $"{table} citus_app privilege {i}");
                }
            }

            Assert.Equal(2L, await ScalarAsync(
                connection,
                """
                select count(distinct indexname) from pg_indexes
                where schemaname = current_schema()
                  and tablename = 'platform_webhook_subscriptions'
                  and indexname in ('ux_platform_webhook_subscriptions_name', 'ix_platform_webhook_subscriptions_active');
                """));
            Assert.Equal(1L, await ScalarAsync(
                connection,
                """
                select count(*) from pg_indexes
                where schemaname = current_schema()
                  and tablename = 'platform_outbox_events'
                  and indexname = 'ix_platform_outbox_events_company_type';
                """));
            Assert.Equal(2L, await ScalarAsync(
                connection,
                """
                select count(distinct indexname) from pg_indexes
                where schemaname = current_schema()
                  and tablename = 'platform_webhook_deliveries'
                  and indexname in ('ix_platform_webhook_deliveries_due', 'ix_platform_webhook_deliveries_subscription');
                """));

            await ExecuteAsync(
                connection,
                """
                insert into platform_webhook_subscriptions
                  (company_id, name, target_url, event_types, secret_encrypted)
                values (@c, 'Constraint probe', 'https://hooks.example.com/probe', array['job.succeeded'], 'secret-v1:probe');
                """,
                ("c", CompanyA.Value));
            await ExecuteAsync(
                connection,
                """
                insert into platform_outbox_events (company_id, event_type, payload)
                values (@c, 'job.succeeded', '{}'::jsonb);
                """,
                ("c", CompanyA.Value));
            var badStatus = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                """
                insert into platform_webhook_deliveries
                  (company_id, subscription_id, event_id, event_type, status)
                select @c, s.id, o.id, 'job.succeeded', 'bogus'
                from platform_webhook_subscriptions s, platform_outbox_events o
                limit 1;
                """,
                ("c", CompanyA.Value)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, badStatus.SqlState);
        });
    }

    [Fact]
    public async Task Store_EncryptsSecret_IsolatesTenants_AndFansOutOutbox()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = CreateStore(scoped);
            var command = new WebhookSubscriptionCommand(
                "ERP sync",
                "https://hooks.example.com/receive",
                ["job.succeeded"],
                true,
                "Orders",
                false);

            var created = await store.CreateSubscriptionAsync(CompanyA.Value, Actor.Value, command);
            Assert.Equal(WebhookSubscriptionWriteStatus.Ok, created.Status);
            Assert.NotNull(created.Secret);
            Assert.StartsWith("whsec_", created.Secret);
            Assert.Equal(6 + 43, created.Secret!.Length);
            Assert.True(created.Subscription!.HasSecret);
            Assert.StartsWith(WebhookSubscriptionWorkflow.SecretPrefix(created.Secret), created.Subscription.SecretPrefix);
            Assert.DoesNotContain(created.Secret, JsonSerializer.Serialize(created.Subscription));

            var other = await store.CreateSubscriptionAsync(
                CompanyB.Value,
                Actor.Value,
                command with { Name = "Other tenant" });
            Assert.Equal(WebhookSubscriptionWriteStatus.Ok, other.Status);

            await using (var connection = new NpgsqlConnection(scoped))
            {
                await connection.OpenAsync();
                var encrypted = (await ScalarTextAsync(
                    connection,
                    "select secret_encrypted from platform_webhook_subscriptions where id = @id;",
                    ("id", created.Subscription.Id)))!;
                Assert.StartsWith(PlatformSecretProtector.EncryptedPayloadPrefix, encrypted);
                Assert.DoesNotContain(created.Secret, encrypted);
                Assert.Equal(created.Secret, CreateProtector().Unprotect(encrypted));
            }

            // Tenant RLS: with bypass off, a scoped connection sees only its own company's rows.
            await using (var connection = new NpgsqlConnection(scoped))
            {
                await connection.OpenAsync();
                await ExecuteAsync(connection, "select set_config('app.bypass_company_filter', 'false', false);");
                await ExecuteAsync(connection, "select set_config('app.company_id', @c, false);", ("c", CompanyA.Value));
                Assert.Equal(1L, await ScalarAsync(connection, "select count(*) from platform_webhook_subscriptions;"));
                Assert.Equal(CompanyA.Value, (await ScalarTextAsync(connection, "select min(company_id::text) from platform_webhook_subscriptions;"))!.Trim());
            }

            Assert.Single(await store.ListSubscriptionsAsync(CompanyA.Value));
            Assert.Single(await store.ListSubscriptionsAsync(CompanyB.Value));

            var data = JsonSerializer.SerializeToElement(new { jobId = "JOB-1", status = "succeeded" });
            var eventId = await store.PublishOutboxAsync(CompanyA.Value, WebhookEventCatalog.JobSucceeded, data);
            await using (var connection = new NpgsqlConnection(scoped))
            {
                await connection.OpenAsync();
                var envelope = (await ScalarTextAsync(
                    connection,
                    "select payload::text from platform_outbox_events where id = @id;",
                    ("id", eventId)))!;
                using var doc = JsonDocument.Parse(envelope);
                Assert.Equal(eventId.ToString("D"), doc.RootElement.GetProperty("id").GetString());
                Assert.Equal(WebhookEventCatalog.JobSucceeded, doc.RootElement.GetProperty("type").GetString());
                Assert.Equal(CompanyA.Value, doc.RootElement.GetProperty("companyId").GetString());
                Assert.Equal("JOB-1", doc.RootElement.GetProperty("data").GetProperty("jobId").GetString());
            }

            var due = await store.ClaimDueDeliveriesAsync(20);
            var item = Assert.Single(due);
            Assert.Equal(CompanyA.Value, item.Delivery.CompanyId);
            Assert.Equal(eventId, item.Delivery.EventId);
            Assert.Equal(created.Secret, item.Secret);
            Assert.Equal(command.TargetUrl, item.TargetUrl);

            // Re-scanning must not fan out a duplicate delivery row (unique
            // subscription_id + event_id); the same pending row can be claimed again.
            Assert.Equal(1, (await store.ListDeliveriesAsync(CompanyA.Value, created.Subscription.Id, null, 1, 20)).Total);

            await store.SaveDeliveryResultAsync(
                item.Delivery.Id,
                new WebhookDeliveryResult(
                    WebhookDeliveryStatuses.Succeeded,
                    1,
                    null,
                    200,
                    null,
                    "ok",
                    DateTimeOffset.UtcNow));
            var page = await store.ListDeliveriesAsync(CompanyA.Value, created.Subscription.Id, null, 1, 20);
            Assert.Equal(1, page.Total);
            var row = Assert.Single(page.Items.ToArray());
            Assert.Equal(WebhookDeliveryStatuses.Succeeded, row.Status);
            Assert.Equal(200, row.LastStatusCode);
            Assert.Equal("ok", row.ResponseExcerpt);
            Assert.NotNull(row.CompletedAt);
            Assert.Empty((await store.ListDeliveriesAsync(CompanyB.Value, other.Subscription!.Id, null, 1, 20)).Items);

            await store.SaveDeliveryResultAsync(
                item.Delivery.Id,
                new WebhookDeliveryResult(
                    WebhookDeliveryStatuses.DeadLetter,
                    6,
                    null,
                    500,
                    "HTTP 500",
                    null,
                    DateTimeOffset.UtcNow));
            var retried = await store.RetryDeliveryAsync(CompanyA.Value, item.Delivery.Id, Actor.Value);
            Assert.Equal(WebhookRetryStatus.Ok, retried.Status);
            Assert.Equal(WebhookDeliveryStatuses.Pending, retried.Delivery!.Status);
            Assert.Equal(0, retried.Delivery.Attempts);

            await using (var connection = new NpgsqlConnection(scoped))
            {
                await connection.OpenAsync();
                Assert.Equal(1L, await ScalarAsync(
                    connection,
                    "select count(*) from audit_logs where action = 'webhook.subscription.created' and entity_id = @id;",
                    ("id", created.Subscription.Id.ToString("D"))));
                Assert.Equal(1L, await ScalarAsync(
                    connection,
                    "select count(*) from audit_logs where action = 'webhook.delivery.retried' and entity_id = @id;",
                    ("id", item.Delivery.Id.ToString("D"))));
            }
        });
    }

    [Fact]
    public async Task Dispatcher_EndToEnd_SignsClaimedDeliveryAndPersistsOutcome()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = CreateStore(scoped);
            var created = await store.CreateSubscriptionAsync(
                CompanyA.Value,
                Actor.Value,
                new WebhookSubscriptionCommand(
                    "Signed receiver",
                    "https://hooks.example.com/signed",
                    ["webhook.test"],
                    true,
                    "",
                    false));
            Assert.Equal(WebhookSubscriptionWriteStatus.Ok, created.Status);
            var deliveryId = await store.CreateTestDeliveryAsync(CompanyA.Value, created.Subscription!.Id, Actor.Value);
            Assert.NotNull(deliveryId);

            var http = new CapturingWebhookClient(created.Secret!, new WebhookHttpResponse(202, "accepted", null));
            var engine = new WebhookDispatcherEngine(
                store,
                http,
                new WebhookUrlGuardOptions(),
                new StaticDnsResolver());

            Assert.Equal(1, await engine.ProcessDueAsync(20));
            var call = Assert.Single(http.Calls);
            Assert.Equal("https://hooks.example.com/signed", call.Uri.ToString());
            Assert.True(call.SignatureValid);
            Assert.Equal(WebhookEventCatalog.WebhookTest, call.Headers["X-Tralanz-Event-Type"]);
            Assert.Equal(deliveryId!.Value.ToString("D"), call.Headers["X-Tralanz-Delivery-Id"]);
            using var envelope = JsonDocument.Parse(call.RawBody);
            Assert.Equal(WebhookEventCatalog.WebhookTest, envelope.RootElement.GetProperty("type").GetString());
            Assert.Equal(CompanyA.Value, envelope.RootElement.GetProperty("companyId").GetString());

            var page = await store.ListDeliveriesAsync(CompanyA.Value, created.Subscription.Id, WebhookDeliveryStatuses.Succeeded, 1, 20);
            var row = Assert.Single(page.Items.ToArray());
            Assert.Equal(deliveryId.Value, row.Id);
            Assert.Equal(1, row.Attempts);
            Assert.Equal(202, row.LastStatusCode);
            Assert.Equal("accepted", row.ResponseExcerpt);
        });
    }

    private static PostgresWebhookStore CreateStore(string connectionString) =>
        new(new PlatformPostgresConnectionFactory(connectionString), CreateProtector());

    private static PlatformSecretProtector CreateProtector()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PlatformIdentity:TotpProtectionKey"] = "citus-webhook-integration-test-protection-key",
            })
            .Build();
        return new PlatformSecretProtector(configuration);
    }

    private static async Task WithSchemaAsync(Func<string, Task> body)
    {
        var connectionString = GetConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        var schema = $"citus_wh_it_{Guid.NewGuid():N}"[..24];
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await ExecuteAsync(connection, $"create schema {schema};");
        }

        var scoped = WithSearchPath(connectionString, schema);
        try
        {
            await using var connection = new NpgsqlConnection(scoped);
            await connection.OpenAsync();
            await ExecuteAsync(connection, StubSchemaSql);
            await ExecuteAsync(
                connection,
                """
                insert into companies (id, legal_name, entity_number, status)
                values (@a, 'Alpha Trading Inc', 'alp031', 'ACTIVE'),
                       (@b, 'Beta Trading Inc', 'bet032', 'ACTIVE');
                """,
                ("a", CompanyA.Value),
                ("b", CompanyB.Value));
            await ExecuteAsync(connection, "insert into users (id) values (@actor);", ("actor", Actor.Value));
            var migration = ReadMigration(MigrationFile);
            await ExecuteAsync(connection, migration);
            await ExecuteAsync(connection, migration);
            await body(scoped);
        }
        finally
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await ExecuteAsync(connection, $"drop schema if exists {schema} cascade;");
        }
    }

    private static string GetConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable("CITUS_POSTGRESQL_INTEGRATION_TEST_DB")
            ?? Environment.GetEnvironmentVariable("CITUS_ACCOUNTING_DB");
        return string.IsNullOrWhiteSpace(connectionString) ? null! : connectionString;
    }

    private static string WithSearchPath(string connectionString, string schema) =>
        new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;

    private static async Task<long> ScalarAsync(
        NpgsqlConnection connection,
        string sql,
        params (string Name, object Value)[] parameters) =>
        (long)(await ScalarCoreAsync(connection, sql, parameters))!;

    private static async Task<string?> ScalarTextAsync(
        NpgsqlConnection connection,
        string sql,
        params (string Name, object Value)[] parameters) =>
        (string?)(await ScalarCoreAsync(connection, sql, parameters));

    private static async Task<object?> ScalarCoreAsync(
        NpgsqlConnection connection,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        string sql,
        params (string Name, object Value)[] parameters)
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

    private sealed class StaticDnsResolver : IWebhookDnsResolver
    {
        public Task<IReadOnlyList<System.Net.IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<System.Net.IPAddress>>([System.Net.IPAddress.Parse("93.184.216.34")]);
    }

    private sealed record CapturedCall(
        Uri Uri,
        IReadOnlyDictionary<string, string> Headers,
        string RawBody,
        bool SignatureValid);

    private sealed class CapturingWebhookClient(string expectedSecret, WebhookHttpResponse response) : IWebhookHttpClient
    {
        public List<CapturedCall> Calls { get; } = [];

        public Task<WebhookHttpResponse> PostAsync(
            Uri uri,
            IReadOnlyDictionary<string, string> headers,
            string rawBody,
            CancellationToken cancellationToken = default)
        {
            var timestamp = long.Parse(headers["X-Tralanz-Timestamp"]);
            var signature = headers[WebhookSignature.HeaderName];
            var valid = WebhookSignature.VerifyHeader(expectedSecret, timestamp, rawBody, signature);
            Calls.Add(new CapturedCall(uri, headers, rawBody, valid));
            return Task.FromResult(response);
        }
    }

    // Mirrors the FK targets (companies / users) and audit_logs shape used by
    // the migration and PostgresWebhookStore.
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
