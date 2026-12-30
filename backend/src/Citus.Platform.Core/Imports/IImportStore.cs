namespace Citus.Platform.Core.Imports;

/// <summary>
/// Company-scoped persistence for staged imports (P2.5). Every read and write
/// receives the caller's company id and must never expose rows of another
/// company. State-changing methods use conditional updates so concurrent
/// callers cannot double-commit or double-import a batch.
/// </summary>
public interface IImportStore
{
    Task<ImportBatchRecord> CreateBatchAsync(
        string companyId,
        string? actorUserId,
        string kind,
        string fileName,
        IReadOnlyList<string> columns,
        IReadOnlyList<CsvDataRow> rows,
        CancellationToken cancellationToken);

    Task<ImportBatchRecord?> GetBatchAsync(
        string companyId,
        Guid batchId,
        CancellationToken cancellationToken);

    Task<ImportBatchPage> ListBatchesAsync(
        string companyId,
        int offset,
        int limit,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ImportRowRecord>> ListRowsAsync(
        string companyId,
        Guid batchId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ImportRowRecord>> ListPreviewRowsAsync(
        string companyId,
        Guid batchId,
        int limit,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ImportBatchErrorRow>> ListErrorRowsAsync(
        string companyId,
        Guid batchId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>
    /// Stores the column-to-field mapping and resets the batch to
    /// <c>uploaded</c> (all rows back to <c>pending</c>, validation cleared).
    /// Returns <c>null</c> when the batch is not in <c>uploaded</c>/<c>validated</c>.
    /// </summary>
    Task<ImportBatchRecord?> SaveMappingAsync(
        string companyId,
        Guid batchId,
        string? actorUserId,
        IReadOnlyDictionary<string, string> mapping,
        CancellationToken cancellationToken);

    /// <summary>
    /// Atomically writes normalized values + per-row status/errors and moves
    /// the batch to <c>validated</c> with refreshed counts.
    /// </summary>
    Task<ImportBatchRecord?> ApplyValidationAsync(
        string companyId,
        Guid batchId,
        string? actorUserId,
        IReadOnlyDictionary<string, string> mapping,
        IReadOnlyList<ImportRowValidationEntry> entries,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves <c>validated</c>/<c>failed</c> to <c>committing</c> and, when
    /// <paramref name="skipInvalid"/> is set, converts invalid rows to
    /// <c>skipped</c> before refreshing the counts.
    /// </summary>
    Task<ImportBatchRecord?> TransitionToCommittingAsync(
        string companyId,
        Guid batchId,
        string? actorUserId,
        bool skipInvalid,
        CancellationToken cancellationToken);

    Task<ImportBatchRecord?> SetJobIdAsync(
        string companyId,
        Guid batchId,
        Guid jobId,
        CancellationToken cancellationToken);

    /// <summary>Reopens a batch left <c>failed</c> by an infrastructure error so an automatic job retry can continue.</summary>
    Task<ImportBatchRecord?> ResumeFailedAsync(
        string companyId,
        Guid batchId,
        CancellationToken cancellationToken);

    Task<ImportRowRecord?> GetNextValidRowAsync(
        string companyId,
        Guid batchId,
        int afterRowNumber,
        CancellationToken cancellationToken);

    Task<ImportBatchRecord?> MarkRowImportedAsync(
        string companyId,
        Guid batchId,
        int rowNumber,
        CancellationToken cancellationToken);

    Task<ImportBatchRecord?> MarkRowFailedAsync(
        string companyId,
        Guid batchId,
        int rowNumber,
        string error,
        CancellationToken cancellationToken);

    Task<ImportBatchRecord?> MarkCompletedAsync(
        string companyId,
        Guid batchId,
        CancellationToken cancellationToken);

    Task<ImportBatchRecord?> MarkFailedAsync(
        string companyId,
        Guid batchId,
        string error,
        CancellationToken cancellationToken);

    Task<ImportBatchRecord?> MarkCancelledAsync(
        string companyId,
        Guid batchId,
        string? actorUserId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Blocks until this worker holds the exclusive advisory lock for the
    /// batch; released when the returned handle is disposed.
    /// </summary>
    Task<IImportBatchLock> AcquireBatchLockAsync(Guid batchId, CancellationToken cancellationToken);
}
