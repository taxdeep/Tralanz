using System.Text.Json;
using Citus.Platform.Core.Imports;
using Citus.Platform.Core.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Citus.Accounting.Api.Imports;

public static class ImportJobTypes
{
    public const string Validate = "import.validate";
    public const string Commit = "import.commit";
}

internal static class ImportJobPayload
{
    public static Guid ReadBatchId(JsonElement payload)
    {
        if (payload.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "batchId", "batch_id" })
            {
                if (!payload.TryGetProperty(name, out var value))
                {
                    continue;
                }

                if (value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var parsed))
                {
                    return parsed;
                }

                if (value.ValueKind != JsonValueKind.String && value.TryGetGuid(out parsed))
                {
                    return parsed;
                }
            }
        }

        throw new JobPermanentException("Import job payload is missing a valid batchId.");
    }

    public static JsonElement Result(ImportBatchRecord batch) =>
        JsonSerializer.SerializeToElement(
            new
            {
                batchId = batch.Id,
                kind = batch.Kind,
                status = batch.Status,
                rowCount = batch.RowCount,
                validCount = batch.ValidCount,
                invalidCount = batch.InvalidCount,
                importedCount = batch.ImportedCount,
                skippedCount = batch.SkippedCount,
            },
            JobJson);

    public static readonly JsonSerializerOptions JobJson = new(JsonSerializerDefaults.Web);
}

/// <summary>
/// P2.5 <c>import.validate</c> handler: runs the full row validation for
/// batches larger than the synchronous threshold and persists the normalized
/// rows + counts.
/// </summary>
public sealed class ImportValidateJobHandler(IServiceScopeFactory scopeFactory) : IJobHandler
{
    public string JobType => ImportJobTypes.Validate;

    public async Task<JobResult> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.CompanyId))
        {
            throw new JobPermanentException("Import validation job has no company.");
        }

        var batchId = ImportJobPayload.ReadBatchId(context.Payload);

        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IImportStore>();
        var workflow = scope.ServiceProvider.GetRequiredService<ImportWorkflow>();

        var batch = await store.GetBatchAsync(context.CompanyId, batchId, cancellationToken)
            ?? throw new JobPermanentException("Import batch was not found in the job's company.");

        if (batch.Status is ImportBatchStatuses.Completed or ImportBatchStatuses.Cancelled or ImportBatchStatuses.Committing)
        {
            return JobResult.Success(ImportJobPayload.Result(batch));
        }

        var outcome = await workflow.ValidateBatchAsync(batch, batch.CreatedByUserId, cancellationToken);
        return outcome.Status switch
        {
            ImportWriteStatus.Ok => JobResult.Success(ImportJobPayload.Result(outcome.Batch!)),
            ImportWriteStatus.InvalidRequest => throw new JobPermanentException(
                outcome.Message ?? "Import batch mapping is invalid."),
            ImportWriteStatus.NotFound => throw new JobPermanentException("Import batch was not found."),
            _ => JobResult.Success(ImportJobPayload.Result(outcome.Batch ?? batch)),
        };
    }
}

/// <summary>
/// P2.5 <c>import.commit</c> handler: processes still-<c>valid</c> rows in
/// row_number order through the kind's <c>CommitAsync</c>. A per-batch
/// advisory lock serializes workers; each row is marked imported/failed after
/// the kind call and failures do not interrupt subsequent rows. Cancellation
/// stops after the current row and records partial counts.
/// </summary>
public sealed class ImportCommitJobHandler(IServiceScopeFactory scopeFactory) : IJobHandler
{
    private const string CompletedEvent = "import.completed";
    private const string FailedEvent = "import.failed";

    public string JobType => ImportJobTypes.Commit;

    public async Task<JobResult> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.CompanyId))
        {
            throw new JobPermanentException("Import commit job has no company.");
        }

        var batchId = ImportJobPayload.ReadBatchId(context.Payload);
        var companyId = context.CompanyId;

        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IImportStore>();
        var catalog = scope.ServiceProvider.GetRequiredService<ImportKindCatalog>();
        var events = scope.ServiceProvider.GetService<IPlatformEventPublisher>();

        var batch = await store.GetBatchAsync(companyId, batchId, cancellationToken)
            ?? throw new JobPermanentException("Import batch was not found in the job's company.");

        if (batch.Status is ImportBatchStatuses.Completed or ImportBatchStatuses.Cancelled)
        {
            return JobResult.Success(ImportJobPayload.Result(batch));
        }

        await using var batchLock = await store.AcquireBatchLockAsync(batchId, cancellationToken);
        batch = await store.GetBatchAsync(companyId, batchId, cancellationToken)
            ?? throw new JobPermanentException("Import batch was not found in the job's company.");

        if (batch.Status is ImportBatchStatuses.Completed or ImportBatchStatuses.Cancelled)
        {
            return JobResult.Success(ImportJobPayload.Result(batch));
        }

        if (batch.Status == ImportBatchStatuses.Failed)
        {
            batch = await store.ResumeFailedAsync(companyId, batchId, cancellationToken) ?? batch;
            if (batch.Status is ImportBatchStatuses.Completed or ImportBatchStatuses.Cancelled)
            {
                return JobResult.Success(ImportJobPayload.Result(batch));
            }
        }

        if (batch.Status != ImportBatchStatuses.Committing)
        {
            throw new JobPermanentException(
                $"Import batch in status '{batch.Status}' is not ready to commit.");
        }

        if (!catalog.TryGet(batch.Kind, out var kind))
        {
            throw new JobPermanentException($"Unknown import kind '{batch.Kind}'.");
        }

        try
        {
            var after = 0;
            var lastPercent = -1;

            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var row = await store.GetNextValidRowAsync(companyId, batchId, after, cancellationToken);
                if (row is null)
                {
                    break;
                }

                after = row.RowNumber;

                ImportRowOutcome outcome;
                try
                {
                    outcome = await kind.CommitAsync(
                        new ImportRowContext(companyId, row.RowNumber, row.Normalized, batch.CreatedByUserId),
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var updated = outcome.Succeeded
                    ? await store.MarkRowImportedAsync(companyId, batchId, row.RowNumber, CancellationToken.None)
                    : await store.MarkRowFailedAsync(
                        companyId,
                        batchId,
                        row.RowNumber,
                        outcome.ErrorMessage ?? "Row import failed.",
                        CancellationToken.None);

                if (updated is null)
                {
                    // The batch left 'committing' (e.g. cancelled concurrently).
                    break;
                }

                batch = updated;
                var processed = batch.ImportedCount + batch.InvalidCount + batch.SkippedCount;
                var percent = batch.RowCount <= 0
                    ? 100
                    : Math.Clamp(processed * 100 / batch.RowCount, 0, 99);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    await context.ReportProgressAsync(percent);
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                var cancelled = await store.MarkCancelledAsync(companyId, batchId, batch.CreatedByUserId, CancellationToken.None);
                return JobResult.Success(ImportJobPayload.Result(cancelled ?? batch));
            }

            var latest = await store.GetBatchAsync(companyId, batchId, CancellationToken.None) ?? batch;
            if (latest.Status is ImportBatchStatuses.Completed or ImportBatchStatuses.Cancelled)
            {
                return JobResult.Success(ImportJobPayload.Result(latest));
            }

            var completed = await store.MarkCompletedAsync(companyId, batchId, CancellationToken.None);
            var finalBatch = completed
                ?? await store.GetBatchAsync(companyId, batchId, CancellationToken.None)
                ?? latest;

            if (completed is not null)
            {
                await context.ReportProgressAsync(100);
                await TryPublishAsync(
                    events,
                    CompletedEvent,
                    companyId,
                    new
                    {
                        batchId,
                        kind = finalBatch.Kind,
                        imported = finalBatch.ImportedCount,
                        skipped = finalBatch.SkippedCount,
                        failed = finalBatch.InvalidCount,
                    });
            }

            return JobResult.Success(ImportJobPayload.Result(finalBatch));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                var cancelled = await store.MarkCancelledAsync(companyId, batchId, batch.CreatedByUserId, CancellationToken.None);
                return JobResult.Success(ImportJobPayload.Result(cancelled ?? batch));
            }
            catch
            {
                return JobResult.Success(ImportJobPayload.Result(batch));
            }
        }
        catch (Exception ex)
        {
            var message = Describe(ex);
            try
            {
                await store.MarkFailedAsync(companyId, batchId, message, CancellationToken.None);
            }
            catch
            {
                // Keep the underlying handler error as the job failure message.
            }

            await TryPublishAsync(
                events,
                FailedEvent,
                companyId,
                new { batchId, kind = batch.Kind, error = message });

            return JobResult.Failure(message);
        }
    }

    private static async Task TryPublishAsync(
        IPlatformEventPublisher? publisher,
        string eventType,
        string companyId,
        object data)
    {
        if (publisher is null)
        {
            return;
        }

        try
        {
            var payload = JsonSerializer.SerializeToElement(data, ImportJobPayload.JobJson);
            await publisher.PublishAsync(eventType, companyId, payload, CancellationToken.None);
        }
        catch
        {
            // Event publication is best-effort and must never undo import results.
        }
    }

    private static string Describe(Exception exception) =>
        string.IsNullOrWhiteSpace(exception.Message) ? exception.GetType().Name : exception.Message;
}
