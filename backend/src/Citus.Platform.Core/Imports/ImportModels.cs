using System.Text.Json;

namespace Citus.Platform.Core.Imports;

/// <summary>Lifecycle states of a staged import batch (platform_import_batches.status).</summary>
public static class ImportBatchStatuses
{
    public const string Uploaded = "uploaded";
    public const string Validated = "validated";
    public const string Committing = "committing";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static readonly IReadOnlyList<string> All =
    [
        Uploaded,
        Validated,
        Committing,
        Completed,
        Failed,
        Cancelled,
    ];

    public static bool IsKnown(string? status) =>
        status is Uploaded or Validated or Committing or Completed or Failed or Cancelled;

    public static bool CanMap(string? status) => status is Uploaded or Validated;

    public static bool CanValidate(string? status) => status is Uploaded or Validated;

    public static bool CanCancelDirect(string? status) => status is Uploaded or Validated;
}

/// <summary>Per-row states of a staged import (platform_import_rows.status).</summary>
public static class ImportRowStatuses
{
    public const string Pending = "pending";
    public const string Valid = "valid";
    public const string Invalid = "invalid";
    public const string Imported = "imported";
    public const string Skipped = "skipped";

    public static readonly IReadOnlyList<string> All = [Pending, Valid, Invalid, Imported, Skipped];

    public static bool IsKnown(string? status) => status is Pending or Valid or Invalid or Imported or Skipped;
}

/// <summary>Hard limits shared by the upload endpoint and the CSV parser.</summary>
public static class ImportLimits
{
    public const int MaxFileBytes = 5 * 1024 * 1024;
    public const int MaxRows = 5000;
    public const int SyncValidateMaxRows = 500;
    public const int PreviewRowCount = 50;
    public const int ErrorSummaryRowCount = 50;
    public const int MaxFileNameLength = 200;
    public const int MaxMappingEntries = 200;
    public const int MaxIdempotencyKeyLength = 200;
}

/// <summary>Persisted platform_import_batches row.</summary>
public sealed record class ImportBatchRecord(
    Guid Id,
    string CompanyId,
    string Kind,
    string Status,
    string FileName,
    int RowCount,
    int ValidCount,
    int InvalidCount,
    int ImportedCount,
    int SkippedCount,
    JsonElement Mapping,
    JsonElement Summary,
    Guid? JobId,
    string? CreatedByUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ValidatedAt,
    DateTimeOffset? CompletedAt);

/// <summary>One staged row decoded from platform_import_rows.</summary>
public sealed record class ImportRowRecord(
    int RowNumber,
    IReadOnlyDictionary<string, string> Raw,
    IReadOnlyDictionary<string, string> Normalized,
    string Status,
    IReadOnlyList<string> Errors);

/// <summary>Row preview/result entry produced by validation.</summary>
public sealed record class ImportRowValidationEntry(
    int RowNumber,
    IReadOnlyDictionary<string, string> Normalized,
    string Status,
    IReadOnlyList<string> Errors);

/// <summary>Compact error summary for a single row.</summary>
public sealed record class ImportBatchErrorRow(int RowNumber, IReadOnlyList<string> Errors);

public sealed record class ImportBatchPage(IReadOnlyList<ImportBatchRecord> Items, int Total);

public enum ImportWriteStatus
{
    Ok,
    NotFound,
    InvalidState,
    InvalidRequest,
}

public sealed record class ImportBatchOutcome(
    ImportWriteStatus Status,
    ImportBatchRecord? Batch = null,
    string? Message = null,
    IReadOnlyList<string>? Errors = null);

/// <summary>Exclusive per-batch worker lease used by the commit handler.</summary>
public interface IImportBatchLock : IAsyncDisposable
{
}
