using System.Text.Json;
using Citus.Platform.Core.Jobs;

namespace Tests.Platform.Jobs;

public sealed class JobWorkflowTests
{
    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new Dictionary<string, object?>());

    [Fact]
    public async Task Enqueue_rejects_invalid_drafts_without_calling_the_store()
    {
        var store = new FakeJobStore();
        var workflow = new JobWorkflow(store);

        var invalid = new JobEnqueueDraft[]
        {
            new() { JobType = null },
            new() { JobType = "   " },
            new() { JobType = "Bad Type!" },
            new() { JobType = "1leading-digit" },
            new() { JobType = "webhook.test", DisplayName = new string('x', JobWorkflow.MaxDisplayNameLength + 1) },
            new() { JobType = "webhook.test", IdempotencyKey = new string('k', JobWorkflow.MaxIdempotencyKeyLength + 1) },
            new() { JobType = "webhook.test", Priority = JobWorkflow.MaxPriority + 1 },
            new() { JobType = "webhook.test", Priority = JobWorkflow.MinPriority - 1 },
            new() { JobType = "webhook.test", MaxAttempts = JobWorkflow.MaxMaxAttempts + 1 },
            new() { JobType = "webhook.test", MaxAttempts = JobWorkflow.MinMaxAttempts - 1 },
        };

        foreach (var draft in invalid)
        {
            var outcome = await workflow.EnqueueAsync(draft, CancellationToken.None);
            Assert.Equal(JobEnqueueStatus.Invalid, outcome.Status);
            Assert.False(string.IsNullOrWhiteSpace(outcome.Message));
            Assert.Null(outcome.Job);
        }

        Assert.Equal(0, store.EnqueueCalls);
        Assert.Equal(JobEnqueueStatus.Invalid, (await workflow.EnqueueAsync(null, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Enqueue_normalizes_draft_and_maps_created_or_existing()
    {
        var store = new FakeJobStore { EnqueueCreated = true };
        var workflow = new JobWorkflow(store);

        var created = await workflow.EnqueueAsync(
            new JobEnqueueDraft
            {
                CompanyId = " C000001 ",
                JobType = "  Webhook.Test ",
                DisplayName = "  Send test webhook  ",
                Payload = JsonSerializer.SerializeToElement(new { url = "https://example.test/hook" }),
                IdempotencyKey = "  key-1  ",
                Priority = 5,
                MaxAttempts = 4,
                CreatedByUserId = " U000001 ",
            },
            CancellationToken.None);

        Assert.Equal(JobEnqueueStatus.Created, created.Status);
        Assert.Same(store.Job, created.Job);
        var request = Assert.IsType<JobEnqueueRequest>(store.LastEnqueue);
        Assert.Equal("webhook.test", request.JobType);
        Assert.Equal("C000001", request.CompanyId);
        Assert.Equal("Send test webhook", request.DisplayName);
        Assert.Equal("key-1", request.IdempotencyKey);
        Assert.Equal("U000001", request.CreatedByUserId);
        Assert.Equal(5, request.Priority);
        Assert.Equal(4, request.MaxAttempts);
        Assert.Equal("https://example.test/hook", request.Payload.GetProperty("url").GetString());

        // Null payload becomes an empty JSON object; defaults fill priority/maxAttempts/displayName.
        store.EnqueueCreated = false;
        var existing = await workflow.EnqueueAsync(
            new JobEnqueueDraft
            {
                CompanyId = "C000001",
                JobType = "import.commit",
                Payload = null,
                IdempotencyKey = "   ",
            },
            CancellationToken.None);

        Assert.Equal(JobEnqueueStatus.Existing, existing.Status);
        var fallback = store.LastEnqueue!;
        Assert.Equal(JsonValueKind.Object, fallback.Payload.ValueKind);
        Assert.Empty(fallback.Payload.EnumerateObject());
        Assert.Equal(JobStateMachine.DefaultPriority, fallback.Priority);
        Assert.Equal(JobStateMachine.DefaultMaxAttempts, fallback.MaxAttempts);
        Assert.Equal(string.Empty, fallback.DisplayName);
        Assert.Null(fallback.IdempotencyKey);
        Assert.Null(fallback.CreatedByUserId);
    }

    [Fact]
    public async Task List_validates_status_and_normalizes_paging_and_query()
    {
        var store = new FakeJobStore();
        var workflow = new JobWorkflow(store);

        var invalid = await workflow.ListAsync("C000001", "bogus", null, 0, 25, CancellationToken.None);
        Assert.Equal(JobListStatus.Invalid, invalid.Status);
        Assert.Contains("bogus", invalid.Message);
        Assert.Null(store.LastFilter);

        var ok = await workflow.ListAsync("C000001", " FAILED ", "  webhook  ", -5, 999, CancellationToken.None);
        Assert.Equal(JobListStatus.Ok, ok.Status);
        Assert.Same(store.Page, ok.Page);
        var filter = Assert.IsType<JobListFilter>(store.LastFilter);
        Assert.Equal("failed", filter.Status);
        Assert.Equal("webhook", filter.Query);
        Assert.Equal(0, filter.Offset);
        Assert.Equal(JobWorkflow.MaxListLimit, filter.Limit);

        await workflow.ListAsync("C000001", "   ", "   ", 50, 0, CancellationToken.None);
        Assert.Null(store.LastFilter!.Status);
        Assert.Null(store.LastFilter.Query);
        Assert.Equal(50, store.LastFilter.Offset);
        Assert.Equal(1, store.LastFilter.Limit);
    }

    [Fact]
    public async Task Cancel_publishes_terminal_event_only_when_the_store_reports_a_transition()
    {
        var store = new FakeJobStore();
        var publisher = new RecordingPublisher();
        var workflow = new JobWorkflow(store, publisher);
        var job = store.Job;
        var cancelled = job with { Status = JobStatuses.Cancelled, CreatedAt = job.CreatedAt };

        store.CancelOutcome = new JobCancelOutcome(JobCancelStatus.Cancelled, cancelled, null, Transitioned: true);
        var outcome = await workflow.CancelAsync("C000001", job.Id, "U000001", CancellationToken.None);
        Assert.Equal(JobCancelStatus.Cancelled, outcome.Status);
        var published = Assert.Single(publisher.Published);
        Assert.Equal(JobEventTypes.Cancelled, published.EventType);
        Assert.Equal(cancelled.CompanyId, published.CompanyId);
        Assert.Equal(cancelled.Id.ToString("D"), published.Data.GetProperty("jobId").GetString());
        Assert.Equal("cancelled", published.Data.GetProperty("status").GetString());

        // Idempotent replay (Transitioned=false) and cancel-request on a running job do not publish.
        store.CancelOutcome = new JobCancelOutcome(JobCancelStatus.Cancelled, cancelled, null, Transitioned: false);
        await workflow.CancelAsync("C000001", job.Id, "U000001", CancellationToken.None);
        store.CancelOutcome = new JobCancelOutcome(
            JobCancelStatus.CancelRequested,
            job with { CancelRequested = true },
            null);
        await workflow.CancelAsync("C000001", job.Id, "U000001", CancellationToken.None);
        Assert.Single(publisher.Published);
    }

    [Fact]
    public async Task Get_events_cancel_and_retry_delegate_to_the_store()
    {
        var store = new FakeJobStore();
        var workflow = new JobWorkflow(store);
        var jobId = Guid.NewGuid();

        Assert.Same(store.Job, await workflow.GetAsync("C000001", jobId, CancellationToken.None));
        Assert.Same(store.Events, await workflow.ListEventsAsync("C000001", jobId, CancellationToken.None));

        var cancel = await workflow.CancelAsync("C000001", jobId, "  U000001 ", CancellationToken.None);
        Assert.Equal(JobCancelStatus.Cancelled, cancel.Status);
        Assert.Equal("U000001", store.LastCancelActor);

        var retry = await workflow.RetryAsync("C000001", jobId, "   ", CancellationToken.None);
        Assert.Equal(JobRetryStatus.Requeued, retry.Status);
        Assert.Null(store.LastRetryActor);
    }

    private sealed class FakeJobStore : IJobStore
    {
        public JobEnqueueRequest? LastEnqueue { get; private set; }

        public int EnqueueCalls { get; private set; }

        public bool EnqueueCreated { get; set; } = true;

        public PlatformJobRecord Job { get; set; } = SampleJob();

        public JobPage Page { get; set; } = new(Array.Empty<PlatformJobRecord>(), 0);

        public JobListFilter? LastFilter { get; private set; }

        public IReadOnlyList<PlatformJobEventRecord>? Events { get; set; } = Array.Empty<PlatformJobEventRecord>();

        public JobCancelOutcome CancelOutcome { get; set; } = new(JobCancelStatus.Cancelled, SampleJob(), null);

        public JobRetryOutcome RetryOutcome { get; set; } = new(JobRetryStatus.Requeued, SampleJob(), null);

        public string? LastCancelActor { get; private set; }

        public string? LastRetryActor { get; private set; }

        public Task<JobEnqueueResult> EnqueueAsync(JobEnqueueRequest request, CancellationToken cancellationToken)
        {
            EnqueueCalls++;
            LastEnqueue = request;
            return Task.FromResult(new JobEnqueueResult(Job, EnqueueCreated));
        }

        public Task<PlatformJobRecord?> GetAsync(string companyId, Guid jobId, CancellationToken cancellationToken) =>
            Task.FromResult<PlatformJobRecord?>(Job);

        public Task<JobPage> ListAsync(string companyId, JobListFilter filter, CancellationToken cancellationToken)
        {
            LastFilter = filter;
            return Task.FromResult(Page);
        }

        public Task<IReadOnlyList<PlatformJobEventRecord>?> ListEventsAsync(
            string companyId,
            Guid jobId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Events);

        public Task<JobCancelOutcome> RequestCancelAsync(
            string companyId,
            Guid jobId,
            string? actorUserId,
            CancellationToken cancellationToken)
        {
            LastCancelActor = actorUserId;
            return Task.FromResult(CancelOutcome);
        }

        public Task<JobRetryOutcome> RequestRetryAsync(
            string companyId,
            Guid jobId,
            string? actorUserId,
            CancellationToken cancellationToken)
        {
            LastRetryActor = actorUserId;
            return Task.FromResult(RetryOutcome);
        }
    }

    private sealed class RecordingPublisher : IPlatformEventPublisher
    {
        public List<(string EventType, string? CompanyId, JsonElement Data)> Published { get; } = new();

        public Task PublishAsync(
            string eventType,
            string? companyId,
            JsonElement data,
            CancellationToken cancellationToken = default)
        {
            Published.Add((eventType, companyId, data));
            return Task.CompletedTask;
        }
    }

    private static PlatformJobRecord SampleJob()
    {
        var now = DateTimeOffset.UtcNow;
        return new PlatformJobRecord(
            Guid.NewGuid(),
            "C000001",
            "webhook.test",
            string.Empty,
            JobStatuses.Queued,
            0,
            EmptyObject,
            null,
            null,
            0,
            JobStateMachine.DefaultMaxAttempts,
            null,
            JobStateMachine.DefaultPriority,
            now,
            false,
            null,
            null,
            now,
            null,
            null);
    }
}
