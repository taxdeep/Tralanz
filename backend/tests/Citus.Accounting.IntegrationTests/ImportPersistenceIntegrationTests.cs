using System.Text.Json;
using Citus.Platform.Core.Imports;
using Citus.Platform.Infrastructure.Persistence;
using Npgsql;
using SharedKernel.Identity;
using Xunit;

namespace Citus.Accounting.IntegrationTests;

/// <summary>
/// DB-backed checks for the P2.5 staged-import migration and PostgreSQL
/// store. Each test uses a throwaway schema with the real FK/audit stubs,
/// applies the additive migration twice, then exercises batch lifecycle,
/// per-row validation/commit transitions, conditional updates, the advisory
/// batch lock, tenant RLS and counts-only audit payloads. Skipped when neither
/// CITUS_POSTGRESQL_INTEGRATION_TEST_DB nor CITUS_ACCOUNTING_DB is set.
/// </summary>
public sealed class ImportPersistenceIntegrationTests
{
    private const string MigrationFile = "2026-12-30-phase2-imports.sql";
    private static readonly CompanyId CompanyA = CompanyId.FromOrdinal(41);
    private static readonly CompanyId CompanyB = CompanyId.FromOrdinal(42);
    private static readonly UserId Actor = UserId.FromOrdinal(43);

    [Fact]
    public async Task Migration_IsIdempotent_EnablesForcedRlsAndCreatesConstraintsIndexesGrants()
    {
        await WithSchemaAsync(async scoped =>
        {
            await using var connection = new NpgsqlConnection(scoped);
            await connection.OpenAsync();

            foreach (var table in new[] { "platform_import_batches", "platform_import_rows" })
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

            Assert.True(await ScalarBoolAsync(
                connection,
                """
                select has_sequence_privilege(
                         'citus_app',
                         format('%I.%I', current_schema(), 'platform_import_rows_id_seq'),
                         'usage')
                   and has_sequence_privilege(
                         'citus_app',
                         format('%I.%I', current_schema(), 'platform_import_rows_id_seq'),
                         'select');
                """));

            Assert.Equal(1L, await ScalarAsync(
                connection,
                """
                select count(*) from pg_indexes
                where schemaname = current_schema()
                  and tablename = 'platform_import_batches'
                  and indexname = 'ix_platform_import_batches_company';
                """));
            Assert.Equal(2L, await ScalarAsync(
                connection,
                """
                select count(distinct indexname) from pg_indexes
                where schemaname = current_schema()
                  and tablename = 'platform_import_rows'
                  and indexname in ('ix_platform_import_rows_batch_status', 'ix_platform_import_rows_company');
                """));

            var batchId = Guid.NewGuid();
            var badStatus = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                """
                insert into platform_import_batches (id, company_id, kind, status)
                values (@id, @c, 'customers', 'bogus');
                """,
                ("id", batchId),
                ("c", CompanyA.Value)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, badStatus.SqlState);

            var blankKind = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                """
                insert into platform_import_batches (id, company_id, kind, status)
                values (@id, @c, '   ', 'uploaded');
                """,
                ("id", batchId),
                ("c", CompanyA.Value)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, blankKind.SqlState);

            var negativeCount = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                """
                insert into platform_import_batches (id, company_id, kind, row_count)
                values (@id, @c, 'customers', -1);
                """,
                ("id", batchId),
                ("c", CompanyA.Value)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, negativeCount.SqlState);

            await ExecuteAsync(
                connection,
                """
                insert into platform_import_batches (id, company_id, kind, status)
                values (@id, @c, 'customers', 'uploaded');
                """,
                ("id", batchId),
                ("c", CompanyA.Value));

            var badRowStatus = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                """
                insert into platform_import_rows (batch_id, company_id, row_number, status)
                values (@id, @c, 1, 'bogus');
                """,
                ("id", batchId),
                ("c", CompanyA.Value)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, badRowStatus.SqlState);

            var zeroRowNumber = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                """
                insert into platform_import_rows (batch_id, company_id, row_number)
                values (@id, @c, 0);
                """,
                ("id", batchId),
                ("c", CompanyA.Value)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, zeroRowNumber.SqlState);

            var missingBatch = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                """
                insert into platform_import_rows (batch_id, company_id, row_number)
                values (@batch, @c, 1);
                """,
                ("batch", Guid.NewGuid()),
                ("c", CompanyA.Value)));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, missingBatch.SqlState);

            await ExecuteAsync(
                connection,
                """
                insert into platform_import_rows (batch_id, company_id, row_number)
                values (@id, @c, 1);
                """,
                ("id", batchId),
                ("c", CompanyA.Value));
            var duplicateRow = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                """
                insert into platform_import_rows (batch_id, company_id, row_number)
                values (@id, @c, 1);
                """,
                ("id", batchId),
                ("c", CompanyA.Value)));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicateRow.SqlState);

            await ExecuteAsync(
                connection,
                "delete from platform_import_batches where id = @id;",
                ("id", batchId));
            Assert.Equal(0L, await ScalarAsync(
                connection,
                "select count(*) from platform_import_rows where batch_id = @id;",
                ("id", batchId)));
        });
    }

    [Fact]
    public async Task Store_PersistsLifecycle_ValidatesRows_AndIsolatesTenants()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = CreateStore(scoped);
            var kind = new FakeKind { ExistingKeys = ["existing co"] };
            var workflow = new ImportWorkflow(store, new ImportKindCatalog([kind]));
            var csv = ImportCsv.Parse(
                "Name,Email\n" +
                "Acme,acme@example.test\n" +
                "Existing Co,\n" +
                "Bad Row,not-an-email\n" +
                "Acme,\n");
            var mapping = new Dictionary<string, string>
            {
                ["Name"] = "displayName",
                ["Email"] = "email",
            };

            var created = await store.CreateBatchAsync(
                CompanyA.Value,
                Actor.Value,
                "customers",
                "customers.csv",
                csv.Headers,
                csv.Rows,
                CancellationToken.None);
            Assert.NotEqual(Guid.Empty, created.Id);
            Assert.Equal(CompanyA.Value, created.CompanyId);
            Assert.Equal("customers", created.Kind);
            Assert.Equal(ImportBatchStatuses.Uploaded, created.Status);
            Assert.Equal("customers.csv", created.FileName);
            Assert.Equal(4, created.RowCount);
            Assert.Equal(0, created.ValidCount + created.InvalidCount + created.ImportedCount + created.SkippedCount);
            Assert.Null(created.JobId);
            Assert.Null(created.ValidatedAt);
            Assert.Null(created.CompletedAt);
            Assert.Equal(Actor.Value, created.CreatedByUserId);
            Assert.Equal(new[] { "Name", "Email" }, ImportBatchJson.ReadColumns(created.Summary));

            await using (var connection = new NpgsqlConnection(scoped))
            {
                await connection.OpenAsync();
                var auditCount = await ScalarAsync(
                    connection,
                    "select count(*) from audit_logs where action = 'import.batch.created' and entity_id = @id;",
                    ("id", created.Id.ToString("D")));
                Assert.Equal(1L, auditCount);
                var payload = (await ScalarTextAsync(
                    connection,
                    "select payload::text from audit_logs where action = 'import.batch.created' and entity_id = @id;",
                    ("id", created.Id.ToString("D"))))!;
                using var doc = JsonDocument.Parse(payload);
                Assert.Equal(created.Id.ToString("D"), doc.RootElement.GetProperty("batchId").GetString());
                Assert.Equal("customers", doc.RootElement.GetProperty("kind").GetString());
                Assert.Equal("customers.csv", doc.RootElement.GetProperty("fileName").GetString());
                Assert.Equal(4, doc.RootElement.GetProperty("rowCount").GetInt32());
                Assert.DoesNotContain("Acme", payload);
                Assert.DoesNotContain("existing", payload, StringComparison.OrdinalIgnoreCase);

                // Tenant RLS: with bypass off, a scoped connection only sees its own company's rows.
                await ExecuteAsync(connection, "select set_config('app.bypass_company_filter', 'false', false);");
                await ExecuteAsync(connection, "select set_config('app.company_id', @c, false);", ("c", CompanyA.Value));
                Assert.Equal(1L, await ScalarAsync(connection, "select count(*) from platform_import_batches;"));
                Assert.Equal(4L, await ScalarAsync(connection, "select count(*) from platform_import_rows;"));
                await ExecuteAsync(connection, "select set_config('app.company_id', @c, false);", ("c", CompanyB.Value));
                Assert.Equal(0L, await ScalarAsync(connection, "select count(*) from platform_import_batches;"));
                Assert.Equal(0L, await ScalarAsync(connection, "select count(*) from platform_import_rows;"));
            }

            Assert.Null(await store.GetBatchAsync(CompanyB.Value, created.Id, CancellationToken.None));
            Assert.Empty(await store.ListRowsAsync(CompanyB.Value, created.Id, CancellationToken.None));
            Assert.Empty(await store.ListPreviewRowsAsync(CompanyB.Value, created.Id, 10, CancellationToken.None));
            Assert.Empty(await store.ListErrorRowsAsync(CompanyB.Value, created.Id, 10, CancellationToken.None));
            var otherPage = await store.ListBatchesAsync(CompanyB.Value, 0, 20, CancellationToken.None);
            Assert.Equal(0, otherPage.Total);
            Assert.Empty(otherPage.Items);

            var page = await store.ListBatchesAsync(CompanyA.Value, 0, 20, CancellationToken.None);
            Assert.Equal(1, page.Total);
            Assert.Equal(created.Id, Assert.Single(page.Items).Id);

            var mapped = await store.SaveMappingAsync(
                CompanyA.Value,
                created.Id,
                Actor.Value,
                mapping,
                CancellationToken.None);
            Assert.NotNull(mapped);
            Assert.Equal(ImportBatchStatuses.Uploaded, mapped!.Status);
            Assert.Equal("displayName", ImportBatchJson.ReadStringMap(mapped.Mapping)["Name"]);
            Assert.Equal("email", ImportBatchJson.ReadStringMap(mapped.Mapping)["Email"]);
            Assert.Null(await store.SaveMappingAsync(CompanyB.Value, created.Id, Actor.Value, mapping, CancellationToken.None));

            var batch = (await store.GetBatchAsync(CompanyA.Value, created.Id, CancellationToken.None))!;
            var validated = await workflow.ValidateBatchAsync(batch, Actor.Value, CancellationToken.None);
            Assert.Equal(ImportWriteStatus.Ok, validated.Status);
            var validatedBatch = validated.Batch!;
            Assert.Equal(ImportBatchStatuses.Validated, validatedBatch.Status);
            Assert.Equal(1, validatedBatch.ValidCount);
            Assert.Equal(3, validatedBatch.InvalidCount);
            Assert.Equal(0, validatedBatch.ImportedCount);
            Assert.Equal(0, validatedBatch.SkippedCount);
            Assert.NotNull(validatedBatch.ValidatedAt);
            Assert.Equal(new[] { "Name", "Email" }, ImportBatchJson.ReadColumns(validatedBatch.Summary));

            var rows = await store.ListRowsAsync(CompanyA.Value, created.Id, CancellationToken.None);
            Assert.Equal(new[] { 1, 2, 3, 4 }, rows.Select(row => row.RowNumber));
            Assert.Equal(ImportRowStatuses.Valid, rows[0].Status);
            Assert.Equal("Acme", rows[0].Normalized["displayName"]);
            Assert.Equal("acme@example.test", rows[0].Normalized["email"]);
            Assert.Empty(rows[0].Errors);
            Assert.Equal(ImportRowStatuses.Invalid, rows[1].Status);
            Assert.Contains(
                "A customer with Display Name 'Existing Co' already exists.",
                rows[1].Errors);
            Assert.Equal(ImportRowStatuses.Invalid, rows[2].Status);
            Assert.Contains("Email must be a valid email address.", rows[2].Errors);
            Assert.Equal(ImportRowStatuses.Invalid, rows[3].Status);
            Assert.Contains(
                "Duplicate Display Name 'Acme' in this batch (first seen at row 1).",
                rows[3].Errors);
            Assert.Equal(string.Empty, rows[3].Normalized["email"]);
            Assert.Equal("Acme", rows[0].Raw["Name"]);
            Assert.Equal("not-an-email", rows[2].Raw["Email"]);

            var preview = await store.ListPreviewRowsAsync(CompanyA.Value, created.Id, 2, CancellationToken.None);
            Assert.Equal(new[] { 1, 2 }, preview.Select(row => row.RowNumber));

            var errorRows = await store.ListErrorRowsAsync(CompanyA.Value, created.Id, 10, CancellationToken.None);
            Assert.Equal(new[] { 2, 3, 4 }, errorRows.Select(row => row.RowNumber));
            Assert.All(errorRows, row => Assert.NotEmpty(row.Errors));

            // Mapping change resets validation state and all rows back to pending.
            var remapped = await store.SaveMappingAsync(
                CompanyA.Value,
                created.Id,
                Actor.Value,
                mapping,
                CancellationToken.None);
            Assert.NotNull(remapped);
            Assert.Equal(ImportBatchStatuses.Uploaded, remapped!.Status);
            Assert.Equal(0, remapped.ValidCount + remapped.InvalidCount);
            Assert.Null(remapped.ValidatedAt);
            var resetRows = await store.ListRowsAsync(CompanyA.Value, created.Id, CancellationToken.None);
            Assert.All(resetRows, row =>
            {
                Assert.Equal(ImportRowStatuses.Pending, row.Status);
                Assert.Empty(row.Errors);
                Assert.Empty(row.Normalized);
            });
            Assert.Equal(new[] { "Name", "Email" }, ImportBatchJson.ReadColumns(remapped.Summary));

            var revalidated = await workflow.ValidateBatchAsync(remapped, Actor.Value, CancellationToken.None);
            Assert.Equal(ImportWriteStatus.Ok, revalidated.Status);
            Assert.Equal(1, revalidated.Batch!.ValidCount);
            Assert.Equal(3, revalidated.Batch.InvalidCount);

            await using (var connection = new NpgsqlConnection(scoped))
            {
                await connection.OpenAsync();
                Assert.Equal(2L, await ScalarAsync(
                    connection,
                    "select count(*) from audit_logs where action = 'import.batch.validated' and entity_id = @id;",
                    ("id", created.Id.ToString("D"))));
                var payload = (await ScalarTextAsync(
                    connection,
                    "select payload::text from audit_logs where action = 'import.batch.validated' and entity_id = @id order by created_at desc limit 1;",
                    ("id", created.Id.ToString("D"))))!;
                using var doc = JsonDocument.Parse(payload);
                Assert.Equal(4, doc.RootElement.GetProperty("rowCount").GetInt32());
                Assert.Equal(1, doc.RootElement.GetProperty("validCount").GetInt32());
                Assert.Equal(3, doc.RootElement.GetProperty("invalidCount").GetInt32());
            }

            var committing = await store.TransitionToCommittingAsync(
                CompanyA.Value,
                created.Id,
                Actor.Value,
                skipInvalid: true,
                CancellationToken.None);
            Assert.NotNull(committing);
            Assert.Equal(ImportBatchStatuses.Committing, committing!.Status);
            Assert.Equal(1, committing.ValidCount);
            Assert.Equal(0, committing.InvalidCount);
            Assert.Equal(3, committing.SkippedCount);
            Assert.Equal(1, committing.Summary.GetProperty("commitAttempt").GetInt32());
            Assert.Null(await store.TransitionToCommittingAsync(
                CompanyA.Value,
                created.Id,
                Actor.Value,
                skipInvalid: true,
                CancellationToken.None));

            await using (var connection = new NpgsqlConnection(scoped))
            {
                await connection.OpenAsync();
                var payload = (await ScalarTextAsync(
                    connection,
                    "select payload::text from audit_logs where action = 'import.batch.committed' and entity_id = @id;",
                    ("id", created.Id.ToString("D"))))!;
                using var doc = JsonDocument.Parse(payload);
                Assert.Equal(4, doc.RootElement.GetProperty("rowCount").GetInt32());
                Assert.Equal(1, doc.RootElement.GetProperty("validCount").GetInt32());
                Assert.Equal(0, doc.RootElement.GetProperty("invalidCount").GetInt32());
                Assert.Equal(3, doc.RootElement.GetProperty("skippedCount").GetInt32());
            }

            var skippedRows = await store.ListRowsAsync(CompanyA.Value, created.Id, CancellationToken.None);
            Assert.Equal(
                new[]
                {
                    ImportRowStatuses.Valid,
                    ImportRowStatuses.Skipped,
                    ImportRowStatuses.Skipped,
                    ImportRowStatuses.Skipped,
                },
                skippedRows.Select(row => row.Status));

            var next = await store.GetNextValidRowAsync(CompanyA.Value, created.Id, 0, CancellationToken.None);
            Assert.NotNull(next);
            Assert.Equal(1, next!.RowNumber);
            Assert.Null(await store.GetNextValidRowAsync(CompanyA.Value, created.Id, 1, CancellationToken.None));
            Assert.Null(await store.GetNextValidRowAsync(CompanyB.Value, created.Id, 0, CancellationToken.None));

            // Rows that are no longer "valid" cannot be marked imported/failed again.
            var afterSkippedFailure = await store.MarkRowFailedAsync(
                CompanyA.Value,
                created.Id,
                2,
                "Should not apply to a skipped row.",
                CancellationToken.None);
            Assert.NotNull(afterSkippedFailure);
            Assert.Equal(0, afterSkippedFailure!.InvalidCount);
            Assert.Equal(ImportRowStatuses.Skipped, (await store.ListRowsAsync(CompanyA.Value, created.Id, CancellationToken.None))[1].Status);

            // Advisory lock is exclusive per batch id.
            var lockKey = "platform_import_batch:" + created.Id.ToString("D");
            await using (var batchLock = await store.AcquireBatchLockAsync(created.Id, CancellationToken.None))
            {
                await using var probe = new NpgsqlConnection(scoped);
                await probe.OpenAsync();
                Assert.False(await ScalarBoolAsync(
                    probe,
                    "select pg_try_advisory_lock(hashtextextended(@key, 0));",
                    ("key", lockKey)));
            }

            await using (var probe = new NpgsqlConnection(scoped))
            {
                await probe.OpenAsync();
                Assert.True(await ScalarBoolAsync(
                    probe,
                    "select pg_try_advisory_lock(hashtextextended(@key, 0));",
                    ("key", lockKey)));
                await ExecuteAsync(probe, "select pg_advisory_unlock_all();");
            }

            var imported = await store.MarkRowImportedAsync(CompanyA.Value, created.Id, 1, CancellationToken.None);
            Assert.NotNull(imported);
            Assert.Equal(1, imported!.ImportedCount);
            var importedAgain = await store.MarkRowImportedAsync(CompanyA.Value, created.Id, 1, CancellationToken.None);
            Assert.NotNull(importedAgain);
            Assert.Equal(1, importedAgain!.ImportedCount);
            Assert.Null(await store.MarkRowImportedAsync(CompanyB.Value, created.Id, 1, CancellationToken.None));

            var completed = await store.MarkCompletedAsync(CompanyA.Value, created.Id, CancellationToken.None);
            Assert.NotNull(completed);
            Assert.Equal(ImportBatchStatuses.Completed, completed!.Status);
            Assert.NotNull(completed.CompletedAt);
            Assert.Equal(1, completed.ImportedCount);
            Assert.Equal(3, completed.SkippedCount);
            Assert.Equal(0, completed.InvalidCount);
            Assert.True(completed.Summary.GetProperty("completed").GetBoolean());
            Assert.Equal(1, completed.Summary.GetProperty("imported").GetInt32());
            Assert.Equal(3, completed.Summary.GetProperty("skipped").GetInt32());
            Assert.Equal(0, completed.Summary.GetProperty("failed").GetInt32());
            Assert.Equal(1, completed.Summary.GetProperty("commitAttempt").GetInt32());
            Assert.Equal(new[] { "Name", "Email" }, ImportBatchJson.ReadColumns(completed.Summary));
            Assert.Null(await store.MarkCompletedAsync(CompanyA.Value, created.Id, CancellationToken.None));
            Assert.Null(await store.TransitionToCommittingAsync(
                CompanyA.Value,
                created.Id,
                Actor.Value,
                skipInvalid: true,
                CancellationToken.None));
            Assert.Null(await store.MarkCancelledAsync(CompanyA.Value, created.Id, Actor.Value, CancellationToken.None));
        });
    }

    [Fact]
    public async Task Store_FailureRetry_JobId_AndCancellationFollowStateGuards()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = CreateStore(scoped);
            var kind = new FakeKind();
            var workflow = new ImportWorkflow(store, new ImportKindCatalog([kind]));

            async Task<Guid> CreateValidatedBatchAsync(string fileName, string csvText)
            {
                var csv = ImportCsv.Parse(csvText);
                var created = await store.CreateBatchAsync(
                    CompanyA.Value,
                    Actor.Value,
                    "customers",
                    fileName,
                    csv.Headers,
                    csv.Rows,
                    CancellationToken.None);
                var mapped = await store.SaveMappingAsync(
                    CompanyA.Value,
                    created.Id,
                    Actor.Value,
                    new Dictionary<string, string> { ["Name"] = "displayName", ["Email"] = "email" },
                    CancellationToken.None);
                var outcome = await workflow.ValidateBatchAsync(mapped!, Actor.Value, CancellationToken.None);
                Assert.Equal(ImportWriteStatus.Ok, outcome.Status);
                return created.Id;
            }

            var threeRows = "Name,Email\nOne,one@example.test\nTwo,two@example.test\nThree,three@example.test\n";
            var batchId = await CreateValidatedBatchAsync("three.csv", threeRows);

            var committing = await store.TransitionToCommittingAsync(
                CompanyA.Value,
                batchId,
                Actor.Value,
                skipInvalid: false,
                CancellationToken.None);
            Assert.NotNull(committing);
            Assert.Equal(3, committing!.ValidCount);
            Assert.Equal(0, committing.SkippedCount);
            Assert.Equal(1, committing.Summary.GetProperty("commitAttempt").GetInt32());

            var importedFirst = await store.MarkRowImportedAsync(CompanyA.Value, batchId, 1, CancellationToken.None);
            Assert.Equal(1, importedFirst!.ImportedCount);

            var failedRow = await store.MarkRowFailedAsync(
                CompanyA.Value,
                batchId,
                2,
                "Customer with this name already exists.",
                CancellationToken.None);
            Assert.NotNull(failedRow);
            Assert.Equal(1, failedRow!.ImportedCount);
            Assert.Equal(1, failedRow.InvalidCount);
            var rowsAfterFailure = await store.ListRowsAsync(CompanyA.Value, batchId, CancellationToken.None);
            Assert.Equal(ImportRowStatuses.Imported, rowsAfterFailure[0].Status);
            Assert.Equal(ImportRowStatuses.Invalid, rowsAfterFailure[1].Status);
            Assert.Equal(new[] { "Customer with this name already exists." }, rowsAfterFailure[1].Errors);
            Assert.Equal(ImportRowStatuses.Valid, rowsAfterFailure[2].Status);
            Assert.Equal(3, (await store.GetNextValidRowAsync(CompanyA.Value, batchId, 1, CancellationToken.None))!.RowNumber);

            var longError = new string('e', 1500);
            var failed = await store.MarkFailedAsync(CompanyA.Value, batchId, longError, CancellationToken.None);
            Assert.NotNull(failed);
            Assert.Equal(ImportBatchStatuses.Failed, failed!.Status);
            Assert.Equal(1, failed.ImportedCount);
            Assert.Equal(1, failed.InvalidCount);
            Assert.Equal(1000, failed.Summary.GetProperty("error").GetString()!.Length);
            Assert.Equal(1, failed.Summary.GetProperty("failed").GetInt32());
            Assert.Null(await store.MarkCompletedAsync(CompanyA.Value, batchId, CancellationToken.None));

            var resumed = await store.ResumeFailedAsync(CompanyA.Value, batchId, CancellationToken.None);
            Assert.NotNull(resumed);
            Assert.Equal(ImportBatchStatuses.Committing, resumed!.Status);
            Assert.Null(await store.ResumeFailedAsync(CompanyA.Value, batchId, CancellationToken.None));
            Assert.Null(await store.ResumeFailedAsync(CompanyB.Value, batchId, CancellationToken.None));

            // Retry only picks up rows still in "valid" — already imported/failed rows are skipped.
            var nextAfterRetry = await store.GetNextValidRowAsync(CompanyA.Value, batchId, 0, CancellationToken.None);
            Assert.NotNull(nextAfterRetry);
            Assert.Equal(3, nextAfterRetry!.RowNumber);
            var importedThird = await store.MarkRowImportedAsync(CompanyA.Value, batchId, 3, CancellationToken.None);
            Assert.Equal(2, importedThird!.ImportedCount);
            Assert.Equal(1, importedThird.InvalidCount);
            var completed = await store.MarkCompletedAsync(CompanyA.Value, batchId, CancellationToken.None);
            Assert.NotNull(completed);
            Assert.Equal(ImportBatchStatuses.Completed, completed!.Status);
            Assert.Equal(2, completed.ImportedCount);
            Assert.Equal(1, completed.InvalidCount);
            Assert.Equal(1, completed.Summary.GetProperty("failed").GetInt32());
            Assert.Null(await store.GetNextValidRowAsync(CompanyA.Value, batchId, 0, CancellationToken.None));

            // Job id only binds while the batch is still in flight.
            var jobBatchId = await CreateValidatedBatchAsync("job.csv", threeRows);
            var jobId = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(scoped))
            {
                await connection.OpenAsync();
                await ExecuteAsync(
                    connection,
                    "insert into platform_jobs (id) values (@id);",
                    ("id", jobId));
            }

            var withJob = await store.SetJobIdAsync(CompanyA.Value, jobBatchId, jobId, CancellationToken.None);
            Assert.NotNull(withJob);
            Assert.Equal(jobId, withJob!.JobId);
            Assert.Equal(jobId, (await store.GetBatchAsync(CompanyA.Value, jobBatchId, CancellationToken.None))!.JobId);
            Assert.Null(await store.SetJobIdAsync(CompanyB.Value, jobBatchId, jobId, CancellationToken.None));
            Assert.Null(await store.SetJobIdAsync(CompanyA.Value, batchId, jobId, CancellationToken.None));

            // Direct cancel from validated leaves rows untouched and records counts in summary.
            var cancelledDirect = await store.MarkCancelledAsync(CompanyA.Value, jobBatchId, Actor.Value, CancellationToken.None);
            Assert.NotNull(cancelledDirect);
            Assert.Equal(ImportBatchStatuses.Cancelled, cancelledDirect!.Status);
            Assert.NotNull(cancelledDirect.CompletedAt);
            Assert.True(cancelledDirect.Summary.GetProperty("cancelled").GetBoolean());
            Assert.Equal(0, cancelledDirect.Summary.GetProperty("imported").GetInt32());
            Assert.Null(await store.MarkCancelledAsync(CompanyA.Value, jobBatchId, Actor.Value, CancellationToken.None));

            // Cancelling while committing keeps already-imported rows and reports partial progress.
            var partialBatchId = await CreateValidatedBatchAsync("partial.csv", threeRows);
            await store.TransitionToCommittingAsync(
                CompanyA.Value,
                partialBatchId,
                Actor.Value,
                skipInvalid: false,
                CancellationToken.None);
            await store.MarkRowImportedAsync(CompanyA.Value, partialBatchId, 1, CancellationToken.None);
            await store.MarkRowFailedAsync(
                CompanyA.Value,
                partialBatchId,
                2,
                "Row two failed.",
                CancellationToken.None);
            var cancelledPartial = await store.MarkCancelledAsync(
                CompanyA.Value,
                partialBatchId,
                Actor.Value,
                CancellationToken.None);
            Assert.NotNull(cancelledPartial);
            Assert.Equal(ImportBatchStatuses.Cancelled, cancelledPartial!.Status);
            Assert.Equal(1, cancelledPartial.ImportedCount);
            Assert.Equal(1, cancelledPartial.InvalidCount);
            Assert.True(cancelledPartial.Summary.GetProperty("cancelled").GetBoolean());
            Assert.Equal(1, cancelledPartial.Summary.GetProperty("imported").GetInt32());
            Assert.Equal(1, cancelledPartial.Summary.GetProperty("failed").GetInt32());
            Assert.Null(await store.MarkRowImportedAsync(CompanyA.Value, partialBatchId, 3, CancellationToken.None));
            Assert.Null(await store.MarkCompletedAsync(CompanyA.Value, partialBatchId, CancellationToken.None));

            await using (var connection = new NpgsqlConnection(scoped))
            {
                await connection.OpenAsync();
                Assert.Equal(2L, await ScalarAsync(
                    connection,
                    "select count(*) from audit_logs where action = 'import.batch.cancelled';"));
                var payload = (await ScalarTextAsync(
                    connection,
                    "select payload::text from audit_logs where action = 'import.batch.cancelled' and entity_id = @id;",
                    ("id", partialBatchId.ToString("D"))))!;
                using var doc = JsonDocument.Parse(payload);
                Assert.Equal(1, doc.RootElement.GetProperty("importedCount").GetInt32());
                Assert.Equal(0, doc.RootElement.GetProperty("skippedCount").GetInt32());
            }
        });
    }

    private static PostgresImportStore CreateStore(string connectionString) =>
        new(new PlatformPostgresConnectionFactory(connectionString));

    private static async Task WithSchemaAsync(Func<string, Task> body)
    {
        var connectionString = GetConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        var schema = $"citus_im_it_{Guid.NewGuid():N}"[..24];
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
            await ExecuteAsync(connection, "select set_config('app.bypass_company_filter', 'true', false);");
            await ExecuteAsync(connection, StubSchemaSql);
            await ExecuteAsync(
                connection,
                """
                insert into companies (id, legal_name, entity_number, status)
                values (@a, 'Alpha Import Co', 'alp041', 'ACTIVE'),
                       (@b, 'Beta Import Co', 'bet042', 'ACTIVE');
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

    private static async Task<bool> ScalarBoolAsync(
        NpgsqlConnection connection,
        string sql,
        params (string Name, object Value)[] parameters) =>
        (bool)(await ScalarCoreAsync(connection, sql, parameters))!;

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

    /// <summary>
    /// Minimal in-test import kind mirroring the customer shape (display name
    /// business key + optional email) used to drive the real workflow/store.
    /// </summary>
    private sealed class FakeKind : IImportKind
    {
        public string Kind => "customers";

        public string DisplayName => "Customers";

        public string EntityLabel => "Customer";

        public IReadOnlyList<string> ExistingKeys { get; init; } = Array.Empty<string>();

        public IReadOnlyList<ImportField> Fields { get; } =
        [
            new("displayName", "Display Name", true, 200),
            new("email", "Email", false, 254, ImportFieldFormats.Email),
        ];

        public IReadOnlyList<string> BusinessKeyFields { get; } = ["displayName"];

        public Task<IReadOnlyCollection<string>> ListExistingBusinessKeysAsync(
            string companyId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyCollection<string>>(ExistingKeys.ToArray());

        public Task<ImportRowValidation> ValidateAsync(
            ImportRowContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(ImportFieldRules.ValidateAndNormalize(Fields, context.Values));

        public Task<ImportRowOutcome> CommitAsync(
            ImportRowContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(ImportRowOutcome.Ok(Guid.NewGuid().ToString("N")));
    }

    // Mirrors the FK targets (companies / users / platform_jobs) and
    // audit_logs shape used by the migration and PostgresImportStore.
    private const string StubSchemaSql =
        """
        create table companies (
          id char(7) primary key,
          legal_name text not null,
          entity_number text not null,
          status text not null
        );
        create table users (id char(7) primary key);
        create table platform_jobs (id uuid primary key);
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
