using System.Text.Json;
using Citus.Platform.Core.Imports;
using Npgsql;
using NpgsqlTypes;

namespace Citus.Platform.Infrastructure.Persistence;

/// <summary>
/// PostgreSQL persistence for P2.5 staged imports (platform_import_batches /
/// platform_import_rows). All queries filter by the caller's company id;
/// state transitions use conditional updates so concurrent callers cannot
/// double-commit a batch. Audit rows carry counts only, never raw row data.
/// </summary>
public sealed class PostgresImportStore : IImportStore
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    private const string BatchColumns =
        "id, company_id, kind, status, file_name, row_count, valid_count, invalid_count, " +
        "imported_count, skipped_count, mapping, summary, job_id, created_by_user_id, " +
        "created_at, validated_at, completed_at";

    private const string RowColumns = "row_number, raw, normalized, status, errors";

    private const int MaxErrorMessageLength = 1000;

    private readonly PlatformPostgresConnectionFactory _connections;

    public PostgresImportStore(PlatformPostgresConnectionFactory connections)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
    }

    public async Task<ImportBatchRecord> CreateBatchAsync(
        string companyId,
        string? actorUserId,
        string kind,
        string fileName,
        IReadOnlyList<string> columns,
        IReadOnlyList<CsvDataRow> rows,
        CancellationToken cancellationToken)
    {
        var batchId = Guid.NewGuid();
        var summaryJson = JsonSerializer.Serialize(new { columns }, WireJson);

        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        ImportBatchRecord created;
        await using (var insertBatch = Command(
            connection,
            transaction,
            $"""
            insert into platform_import_batches
              (id, company_id, kind, file_name, row_count, summary, created_by_user_id)
            values (@id, @company_id, @kind, @file_name, @row_count, @summary::jsonb, @created_by)
            returning {BatchColumns};
            """))
        {
            insertBatch.Parameters.Add(Uuid("id", batchId));
            insertBatch.Parameters.Add(Text("company_id", companyId));
            insertBatch.Parameters.Add(Text("kind", kind));
            insertBatch.Parameters.Add(Text("file_name", fileName));
            insertBatch.Parameters.Add(new NpgsqlParameter("row_count", NpgsqlDbType.Integer) { Value = rows.Count });
            insertBatch.Parameters.Add(new NpgsqlParameter("summary", NpgsqlDbType.Text) { Value = summaryJson });
            insertBatch.Parameters.Add(NullableText("created_by", NormalizeActor(actorUserId)));

            await using var reader = await insertBatch.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Import batch insert returned no row.");
            }

            created = MapBatch(reader);
        }

        if (rows.Count > 0)
        {
            await using var insertRow = Command(
                connection,
                transaction,
                """
                insert into platform_import_rows (batch_id, company_id, row_number, raw)
                values (@batch_id, @company_id, @row_number, @raw::jsonb);
                """);
            var batchParam = Uuid("batch_id", batchId);
            var companyParam = Text("company_id", companyId);
            var rowNumberParam = new NpgsqlParameter("row_number", NpgsqlDbType.Integer);
            var rawParam = new NpgsqlParameter("raw", NpgsqlDbType.Text);
            insertRow.Parameters.Add(batchParam);
            insertRow.Parameters.Add(companyParam);
            insertRow.Parameters.Add(rowNumberParam);
            insertRow.Parameters.Add(rawParam);

            foreach (var row in rows)
            {
                var raw = new Dictionary<string, string>(StringComparer.Ordinal);
                for (var c = 0; c < columns.Count; c++)
                {
                    raw[columns[c]] = c < row.Cells.Count ? row.Cells[c] : string.Empty;
                }

                rowNumberParam.Value = row.RowNumber;
                rawParam.Value = JsonSerializer.Serialize(raw, WireJson);
                await insertRow.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await InsertAuditAsync(
            connection,
            transaction,
            companyId,
            actorUserId,
            batchId,
            "import.batch.created",
            new
            {
                batchId,
                kind,
                fileName,
                rowCount = rows.Count,
            },
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return created;
    }

    public async Task<ImportBatchRecord?> GetBatchAsync(
        string companyId,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"select {BatchColumns} from platform_import_batches where company_id = @company_id and id = @id;");
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Uuid("id", batchId));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapBatch(reader) : null;
    }

    public async Task<ImportBatchPage> ListBatchesAsync(
        string companyId,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);

        int total;
        await using (var count = Command(
            connection,
            null,
            "select count(*)::int from platform_import_batches where company_id = @company_id;"))
        {
            count.Parameters.Add(Text("company_id", companyId));
            total = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken) ?? 0);
        }

        var items = new List<ImportBatchRecord>();
        await using (var page = Command(
            connection,
            null,
            $"""
            select {BatchColumns}
            from platform_import_batches
            where company_id = @company_id
            order by created_at desc, id desc
            limit @limit offset @offset;
            """))
        {
            page.Parameters.Add(Text("company_id", companyId));
            page.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = limit });
            page.Parameters.Add(new NpgsqlParameter("offset", NpgsqlDbType.Integer) { Value = offset });
            await using var reader = await page.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(MapBatch(reader));
            }
        }

        return new ImportBatchPage(items, total);
    }

    public async Task<IReadOnlyList<ImportRowRecord>> ListRowsAsync(
        string companyId,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            select {RowColumns}
            from platform_import_rows
            where company_id = @company_id and batch_id = @batch_id
            order by row_number;
            """);
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Uuid("batch_id", batchId));
        return await ReadRowsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<ImportRowRecord>> ListPreviewRowsAsync(
        string companyId,
        Guid batchId,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            select {RowColumns}
            from platform_import_rows
            where company_id = @company_id and batch_id = @batch_id
            order by row_number
            limit @limit;
            """);
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Uuid("batch_id", batchId));
        command.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = limit });
        return await ReadRowsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<ImportBatchErrorRow>> ListErrorRowsAsync(
        string companyId,
        Guid batchId,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            """
            select row_number, errors
            from platform_import_rows
            where company_id = @company_id and batch_id = @batch_id
              and status in ('invalid', 'skipped')
              and jsonb_array_length(errors) > 0
            order by row_number
            limit @limit;
            """);
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Uuid("batch_id", batchId));
        command.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = limit });

        var rows = new List<ImportBatchErrorRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ImportBatchErrorRow(
                reader.GetInt32(0),
                ReadErrors(reader.GetString(1))));
        }

        return rows;
    }

    public async Task<ImportBatchRecord?> SaveMappingAsync(
        string companyId,
        Guid batchId,
        string? actorUserId,
        IReadOnlyDictionary<string, string> mapping,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        ImportBatchRecord? updated = null;
        await using (var update = Command(
            connection,
            transaction,
            $"""
            update platform_import_batches
               set mapping = @mapping::jsonb,
                   status = 'uploaded',
                   valid_count = 0,
                   invalid_count = 0,
                   imported_count = 0,
                   skipped_count = 0,
                   validated_at = null,
                   completed_at = null,
                   summary = jsonb_build_object('columns', coalesce(summary -> 'columns', '[]'::jsonb))
             where company_id = @company_id and id = @id
               and status in ('uploaded', 'validated')
            returning {BatchColumns};
            """))
        {
            update.Parameters.Add(Text("company_id", companyId));
            update.Parameters.Add(Uuid("id", batchId));
            update.Parameters.Add(new NpgsqlParameter("mapping", NpgsqlDbType.Text)
            {
                Value = JsonSerializer.Serialize(mapping, WireJson),
            });

            await using var reader = await update.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                updated = MapBatch(reader);
            }
        }

        if (updated is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await using (var reset = Command(
            connection,
            transaction,
            """
            update platform_import_rows
               set normalized = '{}'::jsonb, status = 'pending', errors = '[]'::jsonb
             where company_id = @company_id and batch_id = @batch_id;
            """))
        {
            reset.Parameters.Add(Text("company_id", companyId));
            reset.Parameters.Add(Uuid("batch_id", batchId));
            await reset.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<ImportBatchRecord?> ApplyValidationAsync(
        string companyId,
        Guid batchId,
        string? actorUserId,
        IReadOnlyDictionary<string, string> mapping,
        IReadOnlyList<ImportRowValidationEntry> entries,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var status = await LockBatchStatusAsync(connection, transaction, companyId, batchId, cancellationToken);
        if (status is not (ImportBatchStatuses.Uploaded or ImportBatchStatuses.Validated))
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await using (var updateRow = Command(
            connection,
            transaction,
            """
            update platform_import_rows
               set normalized = @normalized::jsonb,
                   status = @status,
                   errors = @errors::jsonb
             where company_id = @company_id and batch_id = @batch_id and row_number = @row_number;
            """))
        {
            var companyParam = Text("company_id", companyId);
            var batchParam = Uuid("batch_id", batchId);
            var rowNumberParam = new NpgsqlParameter("row_number", NpgsqlDbType.Integer);
            var normalizedParam = new NpgsqlParameter("normalized", NpgsqlDbType.Text);
            var statusParam = new NpgsqlParameter("status", NpgsqlDbType.Text);
            var errorsParam = new NpgsqlParameter("errors", NpgsqlDbType.Text);
            updateRow.Parameters.Add(companyParam);
            updateRow.Parameters.Add(batchParam);
            updateRow.Parameters.Add(rowNumberParam);
            updateRow.Parameters.Add(normalizedParam);
            updateRow.Parameters.Add(statusParam);
            updateRow.Parameters.Add(errorsParam);

            foreach (var entry in entries)
            {
                rowNumberParam.Value = entry.RowNumber;
                normalizedParam.Value = JsonSerializer.Serialize(entry.Normalized, WireJson);
                statusParam.Value = entry.Status;
                errorsParam.Value = JsonSerializer.Serialize(entry.Errors, WireJson);
                await updateRow.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        ImportBatchRecord updated;
        await using (var updateBatch = Command(
            connection,
            transaction,
            $"""
            update platform_import_batches
               set mapping = @mapping::jsonb,
                   status = 'validated',
                   validated_at = now(),
                   completed_at = null,
                   valid_count = (select count(*)::int from platform_import_rows r
                                   where r.batch_id = platform_import_batches.id and r.status = 'valid'),
                   invalid_count = (select count(*)::int from platform_import_rows r
                                     where r.batch_id = platform_import_batches.id and r.status = 'invalid'),
                   imported_count = 0,
                   skipped_count = 0
             where company_id = @company_id and id = @id
            returning {BatchColumns};
            """))
        {
            updateBatch.Parameters.Add(Text("company_id", companyId));
            updateBatch.Parameters.Add(Uuid("id", batchId));
            updateBatch.Parameters.Add(new NpgsqlParameter("mapping", NpgsqlDbType.Text)
            {
                Value = JsonSerializer.Serialize(mapping, WireJson),
            });

            await using var reader = await updateBatch.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            updated = MapBatch(reader);
        }

        await InsertAuditAsync(
            connection,
            transaction,
            companyId,
            actorUserId ?? updated.CreatedByUserId,
            batchId,
            "import.batch.validated",
            new
            {
                batchId,
                kind = updated.Kind,
                rowCount = updated.RowCount,
                validCount = updated.ValidCount,
                invalidCount = updated.InvalidCount,
            },
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<ImportBatchRecord?> TransitionToCommittingAsync(
        string companyId,
        Guid batchId,
        string? actorUserId,
        bool skipInvalid,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var status = await LockBatchStatusAsync(connection, transaction, companyId, batchId, cancellationToken);
        if (status is not (ImportBatchStatuses.Validated or ImportBatchStatuses.Failed))
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        if (skipInvalid)
        {
            await using var skip = Command(
                connection,
                transaction,
                """
                update platform_import_rows
                   set status = 'skipped'
                 where company_id = @company_id and batch_id = @batch_id and status = 'invalid';
                """);
            skip.Parameters.Add(Text("company_id", companyId));
            skip.Parameters.Add(Uuid("batch_id", batchId));
            await skip.ExecuteNonQueryAsync(cancellationToken);
        }

        ImportBatchRecord updated;
        await using (var update = Command(
            connection,
            transaction,
            $"""
            update platform_import_batches
               set status = 'committing',
                   completed_at = null,
                   valid_count = (select count(*)::int from platform_import_rows r
                                   where r.batch_id = platform_import_batches.id and r.status = 'valid'),
                   invalid_count = (select count(*)::int from platform_import_rows r
                                     where r.batch_id = platform_import_batches.id and r.status = 'invalid'),
                   skipped_count = (select count(*)::int from platform_import_rows r
                                     where r.batch_id = platform_import_batches.id and r.status = 'skipped'),
                   summary = jsonb_set(
                     coalesce(summary, jsonb_build_object()),
                     array['commitAttempt'],
                     to_jsonb(coalesce((summary ->> 'commitAttempt')::int, 0) + 1),
                     true)
             where company_id = @company_id and id = @id
               and status in ('validated', 'failed')
            returning {BatchColumns};
            """))
        {
            update.Parameters.Add(Text("company_id", companyId));
            update.Parameters.Add(Uuid("id", batchId));

            await using var reader = await update.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            updated = MapBatch(reader);
        }

        await InsertAuditAsync(
            connection,
            transaction,
            companyId,
            actorUserId ?? updated.CreatedByUserId,
            batchId,
            "import.batch.committed",
            new
            {
                batchId,
                kind = updated.Kind,
                rowCount = updated.RowCount,
                validCount = updated.ValidCount,
                invalidCount = updated.InvalidCount,
                skippedCount = updated.SkippedCount,
            },
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<ImportBatchRecord?> SetJobIdAsync(
        string companyId,
        Guid batchId,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            update platform_import_batches
               set job_id = @job_id
             where company_id = @company_id and id = @id
               and status in ('uploaded', 'validated', 'committing', 'failed')
            returning {BatchColumns};
            """);
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Uuid("id", batchId));
        command.Parameters.Add(Uuid("job_id", jobId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapBatch(reader) : null;
    }

    public async Task<ImportBatchRecord?> ResumeFailedAsync(
        string companyId,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            update platform_import_batches
               set status = 'committing'
             where company_id = @company_id and id = @id and status = 'failed'
            returning {BatchColumns};
            """);
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Uuid("id", batchId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapBatch(reader) : null;
    }

    public async Task<ImportRowRecord?> GetNextValidRowAsync(
        string companyId,
        Guid batchId,
        int afterRowNumber,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            select {RowColumns}
            from platform_import_rows
            where company_id = @company_id and batch_id = @batch_id
              and status = 'valid' and row_number > @after_row
            order by row_number
            limit 1;
            """);
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Uuid("batch_id", batchId));
        command.Parameters.Add(new NpgsqlParameter("after_row", NpgsqlDbType.Integer) { Value = afterRowNumber });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapRow(reader) : null;
    }

    public async Task<ImportBatchRecord?> MarkRowImportedAsync(
        string companyId,
        Guid batchId,
        int rowNumber,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var changed = 0;
        await using (var markRow = Command(
            connection,
            transaction,
            """
            update platform_import_rows
               set status = 'imported', errors = '[]'::jsonb
             where company_id = @company_id and batch_id = @batch_id
               and row_number = @row_number and status = 'valid';
            """))
        {
            markRow.Parameters.Add(Text("company_id", companyId));
            markRow.Parameters.Add(Uuid("batch_id", batchId));
            markRow.Parameters.Add(new NpgsqlParameter("row_number", NpgsqlDbType.Integer) { Value = rowNumber });
            changed = await markRow.ExecuteNonQueryAsync(cancellationToken);
        }

        if (changed == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return await GetBatchAsync(companyId, batchId, cancellationToken);
        }

        ImportBatchRecord? updated = null;
        await using (var updateBatch = Command(
            connection,
            transaction,
            $"""
            update platform_import_batches
               set imported_count = imported_count + 1
             where company_id = @company_id and id = @id
               and status in ('committing', 'failed')
            returning {BatchColumns};
            """))
        {
            updateBatch.Parameters.Add(Text("company_id", companyId));
            updateBatch.Parameters.Add(Uuid("id", batchId));
            await using var reader = await updateBatch.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                updated = MapBatch(reader);
            }
        }

        if (updated is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<ImportBatchRecord?> MarkRowFailedAsync(
        string companyId,
        Guid batchId,
        int rowNumber,
        string error,
        CancellationToken cancellationToken)
    {
        var message = Truncate(error, MaxErrorMessageLength);

        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var changed = 0;
        await using (var markRow = Command(
            connection,
            transaction,
            """
            update platform_import_rows
               set status = 'invalid', errors = jsonb_build_array(@error::text)
             where company_id = @company_id and batch_id = @batch_id
               and row_number = @row_number and status = 'valid';
            """))
        {
            markRow.Parameters.Add(Text("company_id", companyId));
            markRow.Parameters.Add(Uuid("batch_id", batchId));
            markRow.Parameters.Add(new NpgsqlParameter("row_number", NpgsqlDbType.Integer) { Value = rowNumber });
            markRow.Parameters.Add(Text("error", message));
            changed = await markRow.ExecuteNonQueryAsync(cancellationToken);
        }

        if (changed == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return await GetBatchAsync(companyId, batchId, cancellationToken);
        }

        ImportBatchRecord? updated = null;
        await using (var updateBatch = Command(
            connection,
            transaction,
            $"""
            update platform_import_batches
               set invalid_count = invalid_count + 1
             where company_id = @company_id and id = @id
               and status in ('committing', 'failed')
            returning {BatchColumns};
            """))
        {
            updateBatch.Parameters.Add(Text("company_id", companyId));
            updateBatch.Parameters.Add(Uuid("id", batchId));
            await using var reader = await updateBatch.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                updated = MapBatch(reader);
            }
        }

        if (updated is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<ImportBatchRecord?> MarkCompletedAsync(
        string companyId,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            update platform_import_batches
               set status = 'completed',
                   completed_at = now(),
                   summary = coalesce(summary, jsonb_build_object()) || jsonb_build_object(
                     'imported', imported_count,
                     'skipped', skipped_count,
                     'failed', invalid_count,
                     'completed', true)
             where company_id = @company_id and id = @id and status = 'committing'
            returning {BatchColumns};
            """);
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Uuid("id", batchId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapBatch(reader) : null;
    }

    public async Task<ImportBatchRecord?> MarkFailedAsync(
        string companyId,
        Guid batchId,
        string error,
        CancellationToken cancellationToken)
    {
        var message = Truncate(error, MaxErrorMessageLength);
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            update platform_import_batches
               set status = 'failed',
                   summary = coalesce(summary, jsonb_build_object()) || jsonb_build_object(
                     'error', @error::text,
                     'failed', invalid_count)
             where company_id = @company_id and id = @id and status = 'committing'
            returning {BatchColumns};
            """);
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Uuid("id", batchId));
        command.Parameters.Add(Text("error", message));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapBatch(reader) : null;
    }

    public async Task<ImportBatchRecord?> MarkCancelledAsync(
        string companyId,
        Guid batchId,
        string? actorUserId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        ImportBatchRecord? updated = null;
        await using (var update = Command(
            connection,
            transaction,
            $"""
            update platform_import_batches
               set status = 'cancelled',
                   completed_at = now(),
                   summary = coalesce(summary, jsonb_build_object()) || jsonb_build_object(
                     'imported', imported_count,
                     'skipped', skipped_count,
                     'failed', invalid_count,
                     'cancelled', true)
             where company_id = @company_id and id = @id
               and status in ('uploaded', 'validated', 'committing')
            returning {BatchColumns};
            """))
        {
            update.Parameters.Add(Text("company_id", companyId));
            update.Parameters.Add(Uuid("id", batchId));
            await using var reader = await update.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                updated = MapBatch(reader);
            }
        }

        if (updated is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await InsertAuditAsync(
            connection,
            transaction,
            companyId,
            actorUserId ?? updated.CreatedByUserId,
            batchId,
            "import.batch.cancelled",
            new
            {
                batchId,
                kind = updated.Kind,
                rowCount = updated.RowCount,
                importedCount = updated.ImportedCount,
                skippedCount = updated.SkippedCount,
            },
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<IImportBatchLock> AcquireBatchLockAsync(
        Guid batchId,
        CancellationToken cancellationToken)
    {
        var connection = await _connections.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "select pg_advisory_lock(hashtextextended(@key, 0));";
            command.Parameters.Add(Text("key", "platform_import_batch:" + batchId.ToString("D")));
            await command.ExecuteNonQueryAsync(cancellationToken);
            return new PostgresImportBatchLock(connection, batchId);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private async Task<string?> LockBatchStatusAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string companyId,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            "select status from platform_import_batches where company_id = @company_id and id = @id for update;");
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Uuid("id", batchId));
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is DBNull or null ? null : Convert.ToString(value);
    }

    private static async Task<List<ImportRowRecord>> ReadRowsAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        var rows = new List<ImportRowRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(MapRow(reader));
        }

        return rows;
    }

    private static ImportBatchRecord MapBatch(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1).Trim(),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetInt32(5),
        reader.GetInt32(6),
        reader.GetInt32(7),
        reader.GetInt32(8),
        reader.GetInt32(9),
        ParseJson(reader.GetString(10)),
        ParseJson(reader.GetString(11)),
        reader.IsDBNull(12) ? null : reader.GetGuid(12),
        reader.IsDBNull(13) ? null : reader.GetString(13).Trim(),
        reader.GetFieldValue<DateTimeOffset>(14),
        reader.IsDBNull(15) ? null : reader.GetFieldValue<DateTimeOffset>(15),
        reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16));

    private static ImportRowRecord MapRow(NpgsqlDataReader reader) => new(
        reader.GetInt32(0),
        ImportBatchJson.ReadStringMap(ParseJson(reader.GetString(1))),
        ImportBatchJson.ReadStringMap(ParseJson(reader.GetString(2))),
        reader.GetString(3),
        ReadErrors(reader.GetString(4)));

    private static IReadOnlyList<string> ReadErrors(string json) =>
        ImportBatchJson.ReadErrors(ParseJson(json));

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static async Task InsertAuditAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string companyId,
        string? actorUserId,
        Guid batchId,
        string action,
        object payload,
        CancellationToken cancellationToken)
    {
        var actor = NormalizeActor(actorUserId);
        await using var command = Command(
            connection,
            transaction,
            """
            insert into audit_logs (id, company_id, actor_type, actor_id, entity_type, entity_id, action, payload)
            values (@id, @company_id, @actor_type, @actor_id, 'import_batch', @entity_id, @action, @payload::jsonb);
            """);
        command.Parameters.Add(Uuid("id", Guid.NewGuid()));
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Text("actor_type", actor is null ? "system" : "user"));
        command.Parameters.Add(NullableText("actor_id", actor));
        command.Parameters.Add(Text("entity_id", batchId.ToString("D")));
        command.Parameters.Add(Text("action", action));
        command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(payload, WireJson),
        });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string? NormalizeActor(string? actorUserId) =>
        string.IsNullOrWhiteSpace(actorUserId) ? null : actorUserId.Trim();

    private static string Truncate(string? message, int maxLength)
    {
        var normalized = string.IsNullOrWhiteSpace(message) ? "Import failed." : message.Trim();
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength];
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        if (transaction is not null)
        {
            command.Transaction = transaction;
        }

        return command;
    }

    private static NpgsqlParameter Text(string name, string value) =>
        new(name, NpgsqlDbType.Text) { Value = value };

    private static NpgsqlParameter NullableText(string name, string? value) =>
        new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Uuid(string name, Guid value) =>
        new(name, NpgsqlDbType.Uuid) { Value = value };

    private sealed class PostgresImportBatchLock : IImportBatchLock
    {
        private readonly NpgsqlConnection _connection;
        private readonly Guid _batchId;

        public PostgresImportBatchLock(NpgsqlConnection connection, Guid batchId)
        {
            _connection = connection;
            _batchId = batchId;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = _connection.CreateCommand();
                command.CommandText = "select pg_advisory_unlock(hashtextextended(@key, 0));";
                command.Parameters.Add(Text("key", "platform_import_batch:" + _batchId.ToString("D")));
                await command.ExecuteNonQueryAsync();
            }
            catch
            {
                // Closing the connection below releases the session lock anyway.
            }

            await _connection.DisposeAsync();
        }
    }
}
