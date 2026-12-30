using System.Text.Json;
using System.Text.RegularExpressions;

namespace Citus.Platform.Core.Jobs;

/// <summary>
/// Company-scoped job store used by API workflows. Every method receives the
/// caller's company id and must never return rows belonging to another company.
/// </summary>
public interface IJobStore
{
    Task<JobEnqueueResult> EnqueueAsync(JobEnqueueRequest request, CancellationToken cancellationToken);

    Task<PlatformJobRecord?> GetAsync(string companyId, Guid jobId, CancellationToken cancellationToken);

    Task<JobPage> ListAsync(string companyId, JobListFilter filter, CancellationToken cancellationToken);

    /// <summary>Returns <c>null</c> when the job does not exist in the company.</summary>
    Task<IReadOnlyList<PlatformJobEventRecord>?> ListEventsAsync(
        string companyId,
        Guid jobId,
        CancellationToken cancellationToken);

    Task<JobCancelOutcome> RequestCancelAsync(
        string companyId,
        Guid jobId,
        string? actorUserId,
        CancellationToken cancellationToken);

    Task<JobRetryOutcome> RequestRetryAsync(
        string companyId,
        Guid jobId,
        string? actorUserId,
        CancellationToken cancellationToken);
}

/// <summary>
/// Cross-tenant worker-side operations of the job queue. Implementations must
/// honor the state machine (only <c>queued</c> -> <c>running</c>, only
/// <c>running</c> -> terminal / requeued) and use row-level locking so
/// concurrent workers never claim the same job.
/// </summary>
public interface IJobQueueStore
{
    Task<PlatformJobRecord?> ClaimNextAsync(
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    Task<bool> RenewLeaseAsync(
        Guid jobId,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    Task<bool> IsCancelRequestedAsync(Guid jobId, CancellationToken cancellationToken);

    Task<int> ReportProgressAsync(Guid jobId, int percent, CancellationToken cancellationToken);

    Task AddEventAsync(
        Guid jobId,
        string level,
        string message,
        JsonElement data,
        CancellationToken cancellationToken);

    Task<PlatformJobRecord?> MarkSucceededAsync(Guid jobId, JsonElement? result, CancellationToken cancellationToken);

    Task<PlatformJobRecord?> MarkFailedAsync(Guid jobId, string errorMessage, CancellationToken cancellationToken);

    Task<PlatformJobRecord?> RescheduleAsync(
        Guid jobId,
        string errorMessage,
        DateTimeOffset availableAt,
        CancellationToken cancellationToken);

    Task<PlatformJobRecord?> MarkCancelledAsync(Guid jobId, CancellationToken cancellationToken);

    Task<JobLeaseRecoveryResult> RecoverExpiredLeasesAsync(DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// API-facing validation layer over <see cref="IJobStore"/>. Validation
/// failures never reach the store.
/// </summary>
public sealed class JobWorkflow
{
    private readonly IJobStore store;
    private readonly IPlatformEventPublisher? eventPublisher;

    public JobWorkflow(IJobStore store, IPlatformEventPublisher? eventPublisher = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.eventPublisher = eventPublisher;
    }
    public const int MaxDisplayNameLength = 200;
    public const int MaxIdempotencyKeyLength = 200;
    public const int MinMaxAttempts = 1;
    public const int MaxMaxAttempts = 10;
    public const int MinPriority = 0;
    public const int MaxPriority = 1000;
    public const int MaxListLimit = 200;

    public async Task<JobEnqueueOutcome> EnqueueAsync(JobEnqueueDraft? draft, CancellationToken cancellationToken)
    {
        if (draft is null)
        {
            return new JobEnqueueOutcome(JobEnqueueStatus.Invalid, null, "Job request is required.");
        }

        var problems = new List<string>();
        var jobType = (draft.JobType ?? string.Empty).Trim().ToLowerInvariant();
        if (jobType.Length == 0)
        {
            problems.Add("Job type is required.");
        }
        else if (!Regex.IsMatch(jobType, JobHandlerCatalog.JobTypePattern))
        {
            problems.Add("Job type must start with a lowercase letter and contain only lowercase letters, digits, '.', '_' or '-' (max 100 characters).");
        }

        var displayName = (draft.DisplayName ?? string.Empty).Trim();
        if (displayName.Length > MaxDisplayNameLength)
        {
            problems.Add($"Display name must be at most {MaxDisplayNameLength} characters.");
        }

        var idempotencyKey = string.IsNullOrWhiteSpace(draft.IdempotencyKey) ? null : draft.IdempotencyKey.Trim();
        if (idempotencyKey is { Length: > MaxIdempotencyKeyLength })
        {
            problems.Add($"Idempotency key must be at most {MaxIdempotencyKeyLength} characters.");
        }

        var priority = draft.Priority ?? JobStateMachine.DefaultPriority;
        if (priority < MinPriority || priority > MaxPriority)
        {
            problems.Add($"Priority must be between {MinPriority} and {MaxPriority}.");
        }

        var maxAttempts = draft.MaxAttempts ?? JobStateMachine.DefaultMaxAttempts;
        if (maxAttempts < MinMaxAttempts || maxAttempts > MaxMaxAttempts)
        {
            problems.Add($"Max attempts must be between {MinMaxAttempts} and {MaxMaxAttempts}.");
        }

        if (problems.Count > 0)
        {
            return new JobEnqueueOutcome(JobEnqueueStatus.Invalid, null, string.Join(" ", problems));
        }

        var payload = draft.Payload is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) }
            ? draft.Payload.Value.Clone()
            : JsonSerializer.SerializeToElement(new Dictionary<string, object?>());

        var createdBy = string.IsNullOrWhiteSpace(draft.CreatedByUserId) ? null : draft.CreatedByUserId.Trim();
        var result = await store.EnqueueAsync(
            new JobEnqueueRequest
            {
                CompanyId = string.IsNullOrWhiteSpace(draft.CompanyId) ? null : draft.CompanyId.Trim(),
                JobType = jobType,
                DisplayName = displayName,
                Payload = payload,
                IdempotencyKey = idempotencyKey,
                Priority = priority,
                MaxAttempts = maxAttempts,
                CreatedByUserId = createdBy,
            },
            cancellationToken);

        return new JobEnqueueOutcome(
            result.Created ? JobEnqueueStatus.Created : JobEnqueueStatus.Existing,
            result.Job,
            null);
    }

    public async Task<JobListOutcome> ListAsync(
        string companyId,
        string? status,
        string? query,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        string? normalizedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            normalizedStatus = status.Trim().ToLowerInvariant();
            if (!JobStatuses.IsKnown(normalizedStatus))
            {
                return new JobListOutcome(
                    JobListStatus.Invalid,
                    null,
                    $"Unknown job status '{status}'. Allowed: {string.Join(", ", JobStatuses.All)}.");
            }
        }

        var normalizedOffset = Math.Max(0, offset);
        var normalizedLimit = Math.Clamp(limit, 1, MaxListLimit);
        var normalizedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var page = await store.ListAsync(
            companyId,
            new JobListFilter(normalizedStatus, normalizedQuery, normalizedOffset, normalizedLimit),
            cancellationToken);
        return new JobListOutcome(JobListStatus.Ok, page, null);
    }

    public Task<PlatformJobRecord?> GetAsync(string companyId, Guid jobId, CancellationToken cancellationToken) =>
        store.GetAsync(companyId, jobId, cancellationToken);

    public Task<IReadOnlyList<PlatformJobEventRecord>?> ListEventsAsync(
        string companyId,
        Guid jobId,
        CancellationToken cancellationToken) =>
        store.ListEventsAsync(companyId, jobId, cancellationToken);

    public async Task<JobCancelOutcome> CancelAsync(
        string companyId,
        Guid jobId,
        string? actorUserId,
        CancellationToken cancellationToken)
    {
        var outcome = await store.RequestCancelAsync(
            companyId,
            jobId,
            NormalizeActor(actorUserId),
            cancellationToken);
        if (outcome.Status == JobCancelStatus.Cancelled &&
            outcome.Transitioned &&
            outcome.Job is not null &&
            eventPublisher is not null)
        {
            // A queued job cancelled through the API reaches its terminal state
            // without the worker, so the terminal platform event is emitted here.
            try
            {
                var data = JsonSerializer.SerializeToElement(
                    new
                    {
                        jobId = outcome.Job.Id,
                        jobType = outcome.Job.JobType,
                        status = outcome.Job.Status,
                        attempts = outcome.Job.Attempts,
                        errorMessage = outcome.Job.ErrorMessage,
                        result = outcome.Job.Result,
                    },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                await eventPublisher.PublishAsync(
                    JobEventTypes.Cancelled,
                    outcome.Job.CompanyId,
                    data,
                    cancellationToken);
            }
            catch
            {
                // Publication is best-effort and must not undo the cancellation.
            }
        }

        return outcome;
    }

    public Task<JobRetryOutcome> RetryAsync(
        string companyId,
        Guid jobId,
        string? actorUserId,
        CancellationToken cancellationToken) =>
        store.RequestRetryAsync(companyId, jobId, NormalizeActor(actorUserId), cancellationToken);

    private static string? NormalizeActor(string? actorUserId) =>
        string.IsNullOrWhiteSpace(actorUserId) ? null : actorUserId.Trim();
}
