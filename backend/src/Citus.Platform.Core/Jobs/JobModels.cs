using System.Text.Json;

namespace Citus.Platform.Core.Jobs;

/// <summary>Persisted row of <c>platform_jobs</c>.</summary>
public sealed record class PlatformJobRecord(
    Guid Id,
    string? CompanyId,
    string JobType,
    string DisplayName,
    string Status,
    int Progress,
    JsonElement Payload,
    JsonElement? Result,
    string? ErrorMessage,
    int Attempts,
    int MaxAttempts,
    string? IdempotencyKey,
    int Priority,
    DateTimeOffset AvailableAt,
    bool CancelRequested,
    DateTimeOffset? LeaseExpiresAt,
    string? CreatedByUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt);

/// <summary>Persisted row of <c>platform_job_events</c>.</summary>
public sealed record class PlatformJobEventRecord(
    long Id,
    Guid JobId,
    string? CompanyId,
    string Level,
    string Message,
    JsonElement Data,
    DateTimeOffset CreatedAt);

public sealed record class JobListFilter(string? Status, string? Query, int Offset, int Limit);

public sealed record class JobPage(IReadOnlyList<PlatformJobRecord> Items, int Total);

/// <summary>Raw job creation request as received from an endpoint or service path.</summary>
public sealed record class JobEnqueueDraft
{
    public string? CompanyId { get; init; }

    public string? JobType { get; init; }

    public string? DisplayName { get; init; }

    public JsonElement? Payload { get; init; }

    public string? IdempotencyKey { get; init; }

    public int? Priority { get; init; }

    public int? MaxAttempts { get; init; }

    public string? CreatedByUserId { get; init; }
}

/// <summary>Validated + normalized creation request passed to the store.</summary>
public sealed record class JobEnqueueRequest
{
    public required string JobType { get; init; }

    public string? CompanyId { get; init; }

    public string DisplayName { get; init; } = string.Empty;

    public required JsonElement Payload { get; init; }

    public string? IdempotencyKey { get; init; }

    public int Priority { get; init; } = JobStateMachine.DefaultPriority;

    public int MaxAttempts { get; init; } = JobStateMachine.DefaultMaxAttempts;

    public string? CreatedByUserId { get; init; }
}

public sealed record class JobEnqueueResult(PlatformJobRecord Job, bool Created);

public enum JobEnqueueStatus
{
    Created,
    Existing,
    Invalid,
}

public sealed record class JobEnqueueOutcome(JobEnqueueStatus Status, PlatformJobRecord? Job, string? Message);

public enum JobListStatus
{
    Ok,
    Invalid,
}

public sealed record class JobListOutcome(JobListStatus Status, JobPage? Page, string? Message);

public enum JobCancelStatus
{
    Cancelled,
    CancelRequested,
    NotFound,
    NotCancellable,
}

public sealed record class JobCancelOutcome(
    JobCancelStatus Status,
    PlatformJobRecord? Job,
    string? Message,
    bool Transitioned = false);

public enum JobRetryStatus
{
    Requeued,
    NotFound,
    NotRetryable,
}

public sealed record class JobRetryOutcome(JobRetryStatus Status, PlatformJobRecord? Job, string? Message);

public sealed record class JobLeaseRecoveryResult(int Requeued, IReadOnlyList<PlatformJobRecord> Failed)
{
    public static JobLeaseRecoveryResult Empty { get; } = new(0, Array.Empty<PlatformJobRecord>());
}

public enum JobRunOutcome
{
    Idle,
    Succeeded,
    RetryScheduled,
    Failed,
    Cancelled,
    Interrupted,
}

public sealed record class JobRunResult(JobRunOutcome Outcome, Guid JobId, string? ErrorMessage)
{
    public static JobRunResult Idle { get; } = new(JobRunOutcome.Idle, Guid.Empty, null);

    public bool Claimed => Outcome != JobRunOutcome.Idle;
}
