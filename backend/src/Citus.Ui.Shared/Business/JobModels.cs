using System.Text.Json;

namespace Citus.Ui.Shared.Business;

/// <summary>Job lifecycle statuses as displayed by the business UI.</summary>
public static class JobStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static readonly IReadOnlyList<string> All = [Queued, Running, Succeeded, Failed, Cancelled];

    public static bool IsKnown(string? status) =>
        status is Queued or Running or Succeeded or Failed or Cancelled;

    public static bool IsActive(string? status) => status is Queued or Running;

    public static bool IsTerminal(string? status) => status is Succeeded or Failed or Cancelled;

    public static bool IsRetryable(string? status) => status is Failed or Cancelled;

    public static string DisplayLabel(string? status) => status switch
    {
        Queued => "Queued",
        Running => "Running",
        Succeeded => "Succeeded",
        Failed => "Failed",
        Cancelled => "Cancelled",
        _ => string.IsNullOrWhiteSpace(status) ? "Unknown" : status,
    };
}

/// <summary>Wire summary of one background job (<c>/accounting/jobs</c>).</summary>
public sealed record class JobSummary
{
    public Guid Id { get; init; }

    public string JobType { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string Status { get; init; } = JobStatuses.Queued;

    public int Progress { get; init; }

    public string? ErrorMessage { get; init; }

    public int Attempts { get; init; }

    public int MaxAttempts { get; init; }

    public string? IdempotencyKey { get; init; }

    public int Priority { get; init; }

    public DateTimeOffset AvailableAt { get; init; }

    public bool CancelRequested { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public JsonElement? Result { get; init; }
}

/// <summary>Wire summary of one job event (<c>/accounting/jobs/{id}/events</c>).</summary>
public sealed record class JobEventSummary
{
    public long Id { get; init; }

    public string Level { get; init; } = "info";

    public string Message { get; init; } = string.Empty;

    public JsonElement? Data { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}
