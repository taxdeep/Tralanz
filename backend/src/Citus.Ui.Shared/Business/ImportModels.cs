using System.Text.Json;

namespace Citus.Ui.Shared.Business;

/// <summary>Import batch lifecycle statuses mirrored for the business UI.</summary>
public static class ImportBatchStatusUi
{
    public const string Uploaded = "uploaded";
    public const string Validated = "validated";
    public const string Committing = "committing";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static readonly IReadOnlyList<string> All =
    [
        Uploaded, Validated, Committing, Completed, Failed, Cancelled,
    ];

    public static bool IsKnown(string? status) =>
        status is Uploaded or Validated or Committing or Completed or Failed or Cancelled;

    /// <summary>Statuses whose outcome is still pending (used for polling).</summary>
    public static bool IsInFlight(string? status) => status is Committing;

    public static bool CanMap(string? status) => status is Uploaded or Validated;

    public static bool CanValidate(string? status) => status is Uploaded or Validated;

    public static bool CanCommit(string? status) => status is Validated or Failed;

    public static bool CanCancel(string? status) => status is Uploaded or Validated or Committing;

    public static string DisplayLabel(string? status) => status switch
    {
        Uploaded => "Uploaded",
        Validated => "Validated",
        Committing => "Committing",
        Completed => "Completed",
        Failed => "Failed",
        Cancelled => "Cancelled",
        _ => string.IsNullOrWhiteSpace(status) ? "Unknown" : status,
    };

    public static string Color(string? status) => status switch
    {
        Uploaded => "default",
        Validated => "blue",
        Committing => "orange",
        Completed => "green",
        Failed => "red",
        Cancelled => "default",
        _ => "default",
    };
}

/// <summary>Per-row statuses inside an import batch.</summary>
public static class ImportRowStatusUi
{
    public const string Pending = "pending";
    public const string Valid = "valid";
    public const string Invalid = "invalid";
    public const string Imported = "imported";
    public const string Skipped = "skipped";

    public static readonly IReadOnlyList<string> All =
    [
        Pending, Valid, Invalid, Imported, Skipped,
    ];

    public static bool IsError(string? status) => status is Invalid or Skipped;

    public static string DisplayLabel(string? status) => status switch
    {
        Pending => "Pending",
        Valid => "Valid",
        Invalid => "Invalid",
        Imported => "Imported",
        Skipped => "Skipped",
        _ => string.IsNullOrWhiteSpace(status) ? "Unknown" : status,
    };

    public static string Color(string? status) => status switch
    {
        Valid => "blue",
        Invalid => "red",
        Imported => "green",
        Skipped => "orange",
        _ => "default",
    };
}

/// <summary>Field definition exposed by <c>GET /accounting/imports/kinds</c>.</summary>
public sealed record class ImportFieldSummary
{
    public string Key { get; init; } = string.Empty;

    public string Label { get; init; } = string.Empty;

    public bool Required { get; init; }

    public int MaxLength { get; init; }

    public string Format { get; init; } = "text";

    public string? HelpText { get; init; }
}

/// <summary>One import kind (customers, vendors, …) with its field catalog.</summary>
public sealed record class ImportKindSummary
{
    public string Kind { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string EntityLabel { get; init; } = string.Empty;

    public IReadOnlyList<string> BusinessKeyFields { get; init; } = Array.Empty<string>();

    public IReadOnlyList<ImportFieldSummary> Fields { get; init; } = Array.Empty<ImportFieldSummary>();
}

/// <summary>One row of a batch as returned by the preview endpoint.</summary>
public sealed record class ImportRowSummary
{
    public int RowNumber { get; init; }

    public IReadOnlyDictionary<string, string> Raw { get; init; } = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> Normalized { get; init; } = new Dictionary<string, string>();

    public string Status { get; init; } = ImportRowStatusUi.Pending;

    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

/// <summary>Error summary entry attached to a batch detail.</summary>
public sealed record class ImportBatchErrorRow
{
    public int RowNumber { get; init; }

    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

/// <summary>Wire summary of one import batch (<c>GET /accounting/imports</c>).</summary>
public sealed record class ImportBatchSummary
{
    public Guid Id { get; init; }

    public string Kind { get; init; } = string.Empty;

    public string Status { get; init; } = string.Empty;

    public string FileName { get; init; } = string.Empty;

    public int RowCount { get; init; }

    public int ValidCount { get; init; }

    public int InvalidCount { get; init; }

    public int ImportedCount { get; init; }

    public int SkippedCount { get; init; }

    public IReadOnlyDictionary<string, string> Mapping { get; init; } = new Dictionary<string, string>();

    public Guid? JobId { get; init; }

    public string? CreatedByUserId { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? ValidatedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public JsonElement Summary { get; init; }
}

/// <summary>Full batch detail with preview rows and error summary.</summary>
public sealed record class ImportBatchDetail
{
    public Guid Id { get; init; }

    public string Kind { get; init; } = string.Empty;

    public string Status { get; init; } = string.Empty;

    public string FileName { get; init; } = string.Empty;

    public int RowCount { get; init; }

    public int ValidCount { get; init; }

    public int InvalidCount { get; init; }

    public int ImportedCount { get; init; }

    public int SkippedCount { get; init; }

    public IReadOnlyDictionary<string, string> Mapping { get; init; } = new Dictionary<string, string>();

    public JsonElement Summary { get; init; }

    public Guid? JobId { get; init; }

    public string? CreatedByUserId { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? ValidatedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public IReadOnlyList<string> Columns { get; init; } = Array.Empty<string>();

    public IReadOnlyList<ImportRowSummary> Rows { get; init; } = Array.Empty<ImportRowSummary>();

    public IReadOnlyList<ImportBatchErrorRow> Errors { get; init; } = Array.Empty<ImportBatchErrorRow>();
}

/// <summary>Reads the small <c>summary</c> jsonb contract attached to a batch.</summary>
public static class ImportSummaryUi
{
    public static string? ReadString(JsonElement summary, string property)
    {
        if (summary.ValueKind == JsonValueKind.Object &&
            summary.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        return null;
    }

    public static bool ReadBool(JsonElement summary, string property)
    {
        if (summary.ValueKind == JsonValueKind.Object &&
            summary.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        return false;
    }

    public static int ReadInt(JsonElement summary, string property, int fallback = 0)
    {
        if (summary.ValueKind == JsonValueKind.Object &&
            summary.TryGetProperty(property, out var value) &&
            value.TryGetInt32(out var parsed))
        {
            return parsed;
        }

        return fallback;
    }
}
