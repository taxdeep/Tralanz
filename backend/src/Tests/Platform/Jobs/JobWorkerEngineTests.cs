using System.Text.Json;
using Citus.Platform.Core.Jobs;

namespace Tests.Platform.Jobs;

public sealed class JobWorkerEngineTests
{
    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new Dictionary<string, object?>());

    [Fact]
    public async Task ProcessNext_returns_idle_when_queue_is_empty()
    {
        var store = new FakeQueueStore();
        var publisher = new RecordingPublisher();
        var engine = NewEngine(store, publisher);

        var outcome = await engine.ProcessNextAsync(CancellationToken.None);

        Assert.Equal(JobRunOutcome.Idle, outcome.Outcome);
        Assert.False(outcome.Claimed);
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task ProcessNext_fails_unregistered_job_types_without_retry()
    {
        var store = new FakeQueueStore();
        var publisher = new RecordingPublisher();
        var job = store.Seed("mystery.job", maxAttempts: 3);
        var engine = NewEngine(store, publisher);

        var outcome = await engine.ProcessNextAsync(CancellationToken.None);

        Assert.Equal(JobRunOutcome.Failed, outcome.Outcome);
        Assert.Contains("No handler is registered", outcome.ErrorMessage);
        var stored = store.Get(job.Id);
        Assert.Equal(JobStatuses.Failed, stored.Status);
        Assert.Equal(1, stored.Attempts);
        Assert.Empty(store.Reschedules);
        var published = Assert.Single(publisher.Published);
        Assert.Equal(JobEventTypes.Failed, published.EventType);
        Assert.Equal(job.Id.ToString("D"), published.Data.GetProperty("jobId").GetString());
    }

    [Fact]
    public async Task ProcessNext_success_reports_progress_events_and_publishes_succeeded()
    {
        var store = new FakeQueueStore();
        var publisher = new RecordingPublisher();
        var job = store.Seed("report.export", companyId: "C000007");
        var handler = new DelegateHandler("report.export", async (context, cancellationToken) =>
        {
            await context.ReportProgressAsync(40, "Halfway");
            await context.ReportProgressAsync(150);
            await context.EventAsync("Exported rows", JsonSerializer.SerializeToElement(new { rows = 12 }));
            return JobResult.Success(JsonSerializer.SerializeToElement(new { rows = 12 }));
        });
        var engine = NewEngine(store, publisher, handler);

        var outcome = await engine.ProcessNextAsync(CancellationToken.None);

        Assert.Equal(JobRunOutcome.Succeeded, outcome.Outcome);
        var stored = store.Get(job.Id);
        Assert.Equal(JobStatuses.Succeeded, stored.Status);
        Assert.Equal(100, stored.Progress);
        Assert.Equal(12, stored.Result!.Value.GetProperty("rows").GetInt32());

        Assert.Equal(new[] { 40, 100 }, store.ProgressUpdates);
        Assert.Contains(store.Events, e => e.Message == "Halfway" && e.Level == JobEventLevels.Info);
        Assert.Contains(store.Events, e => e.Message == "Exported rows" && e.Level == JobEventLevels.Info);

        var published = Assert.Single(publisher.Published);
        Assert.Equal(JobEventTypes.Succeeded, published.EventType);
        Assert.Equal("C000007", published.CompanyId);
        Assert.Equal(job.Id.ToString("D"), published.Data.GetProperty("jobId").GetString());
        Assert.Equal("succeeded", published.Data.GetProperty("status").GetString());
        Assert.Equal(12, published.Data.GetProperty("result").GetProperty("rows").GetInt32());
    }

    [Fact]
    public async Task ProcessNext_publisher_failure_does_not_undo_the_successful_transition()
    {
        var store = new FakeQueueStore();
        var publisher = new RecordingPublisher { FailuresRemaining = 1 };
        var job = store.Seed("report.export");
        var handler = new DelegateHandler("report.export", (_, _) => Task.FromResult(JobResult.Success()));
        var engine = NewEngine(store, publisher, handler);

        var outcome = await engine.ProcessNextAsync(CancellationToken.None);

        Assert.Equal(JobRunOutcome.Succeeded, outcome.Outcome);
        Assert.Equal(JobStatuses.Succeeded, store.Get(job.Id).Status);
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task ProcessNext_retryable_failure_reschedules_with_backoff_then_fails_at_max_attempts()
    {
        var store = new FakeQueueStore();
        var publisher = new RecordingPublisher();
        var job = store.Seed("import.commit", maxAttempts: 2);
        var handler = new DelegateHandler(
            "import.commit",
            (_, _) => Task.FromResult(JobResult.Failure("temporary glitch")));
        var engine = NewEngine(store, publisher, handler);

        var before = DateTimeOffset.UtcNow;
        var first = await engine.ProcessNextAsync(CancellationToken.None);
        var after = DateTimeOffset.UtcNow;

        Assert.Equal(JobRunOutcome.RetryScheduled, first.Outcome);
        var rescheduledJob = store.Get(job.Id);
        Assert.Equal(JobStatuses.Queued, rescheduledJob.Status);
        Assert.Equal(1, rescheduledJob.Attempts);
        Assert.Equal("temporary glitch", rescheduledJob.ErrorMessage);
        var reschedule = Assert.Single(store.Reschedules);
        Assert.Equal(job.Id, reschedule.JobId);
        Assert.InRange(
            reschedule.AvailableAt,
            before.AddSeconds(15).AddMilliseconds(-50),
            after.AddSeconds(15).AddMilliseconds(50));
        Assert.Empty(publisher.Published);

        // The job is not due yet, so a second claim attempt finds nothing.
        Assert.Equal(JobRunOutcome.Idle, (await engine.ProcessNextAsync(CancellationToken.None)).Outcome);

        // Once due, the second attempt hits maxAttempts and fails permanently.
        store.MakeDue(job.Id);
        var second = await engine.ProcessNextAsync(CancellationToken.None);
        Assert.Equal(JobRunOutcome.Failed, second.Outcome);
        var failedJob = store.Get(job.Id);
        Assert.Equal(JobStatuses.Failed, failedJob.Status);
        Assert.Equal(2, failedJob.Attempts);
        Assert.Equal("temporary glitch", failedJob.ErrorMessage);
        var published = Assert.Single(publisher.Published);
        Assert.Equal(JobEventTypes.Failed, published.EventType);
    }

    [Fact]
    public async Task ProcessNext_exception_is_retryable_until_attempts_are_exhausted()
    {
        var store = new FakeQueueStore();
        var publisher = new RecordingPublisher();
        var job = store.Seed("import.commit", maxAttempts: 3);
        var calls = 0;
        var handler = new DelegateHandler("import.commit", (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("connection reset");
        });
        var engine = NewEngine(store, publisher, handler);

        var outcome = await engine.ProcessNextAsync(CancellationToken.None);

        Assert.Equal(JobRunOutcome.RetryScheduled, outcome.Outcome);
        Assert.Equal(1, calls);
        var stored = store.Get(job.Id);
        Assert.Equal(JobStatuses.Queued, stored.Status);
        Assert.Equal(1, stored.Attempts);
        Assert.Equal("connection reset", stored.ErrorMessage);
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task ProcessNext_permanent_exception_fails_immediately()
    {
        var store = new FakeQueueStore();
        var publisher = new RecordingPublisher();
        var job = store.Seed("import.commit", maxAttempts: 3);
        var handler = new DelegateHandler(
            "import.commit",
            (_, _) => throw new JobPermanentException("invalid payload"));
        var engine = NewEngine(store, publisher, handler);

        var outcome = await engine.ProcessNextAsync(CancellationToken.None);

        Assert.Equal(JobRunOutcome.Failed, outcome.Outcome);
        var stored = store.Get(job.Id);
        Assert.Equal(JobStatuses.Failed, stored.Status);
        Assert.Equal(1, stored.Attempts);
        Assert.Equal("invalid payload", stored.ErrorMessage);
        Assert.Empty(store.Reschedules);
        var published = Assert.Single(publisher.Published);
        Assert.Equal(JobEventTypes.Failed, published.EventType);
    }

    [Fact]
    public async Task ProcessNext_cancellation_request_moves_running_job_to_cancelled()
    {
        var store = new FakeQueueStore();
        var publisher = new RecordingPublisher();
        var job = store.Seed("test.wait", maxAttempts: 3);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler("test.wait", async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return JobResult.Success();
        });
        var engine = NewEngine(
            store,
            publisher,
            handler,
            new JobWorkerEngineOptions
            {
                LeaseDuration = TimeSpan.FromMinutes(1),
                HeartbeatInterval = TimeSpan.FromMilliseconds(40),
                CancellationPollInterval = TimeSpan.FromMilliseconds(10),
            });

        var run = engine.ProcessNextAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.RequestCancel(job.Id);

        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(JobRunOutcome.Cancelled, outcome.Outcome);
        var stored = store.Get(job.Id);
        Assert.Equal(JobStatuses.Cancelled, stored.Status);
        Assert.Empty(store.Reschedules);
        var published = Assert.Single(publisher.Published);
        Assert.Equal(JobEventTypes.Cancelled, published.EventType);
        Assert.Equal(job.Id.ToString("D"), published.Data.GetProperty("jobId").GetString());
    }

    [Fact]
    public async Task ProcessNext_leaves_job_running_when_host_shutdown_causes_a_handler_exception()
    {
        var store = new FakeQueueStore();
        var publisher = new RecordingPublisher();
        var job = store.Seed("test.shutdown", maxAttempts: 3);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler("test.shutdown", async (_, _) =>
        {
            started.TrySetResult();
            await release.Task;
            throw new InvalidOperationException("database connection closed during shutdown");
        });
        var engine = NewEngine(store, publisher, handler);
        using var stopping = new CancellationTokenSource();

        var run = engine.ProcessNextAsync(stopping.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await stopping.CancelAsync();
        release.SetResult();

        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(JobRunOutcome.Interrupted, outcome.Outcome);
        var stored = store.Get(job.Id);
        Assert.Equal(JobStatuses.Running, stored.Status);
        Assert.Null(stored.ErrorMessage);
        Assert.Empty(store.Reschedules);
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task RecoverExpiredLeases_publishes_failed_events_for_exhausted_jobs()
    {
        var store = new FakeQueueStore();
        var publisher = new RecordingPublisher();
        var failedJob = store.Seed("test.recovery") with { Status = JobStatuses.Failed };
        store.Recovery = new JobLeaseRecoveryResult(2, [failedJob]);
        var engine = NewEngine(store, publisher);

        var recovered = await engine.RecoverExpiredLeasesAsync();

        Assert.Equal(2, recovered.Requeued);
        var published = Assert.Single(publisher.Published);
        Assert.Equal(JobEventTypes.Failed, published.EventType);
        Assert.Equal(failedJob.Id.ToString("D"), published.Data.GetProperty("jobId").GetString());
        Assert.Equal("failed", published.Data.GetProperty("status").GetString());
    }

    private static JobWorkerEngine NewEngine(
        FakeQueueStore store,
        RecordingPublisher publisher,
        params IJobHandler[] handlers) =>
        new(store, new JobHandlerCatalog(handlers), publisher);

    private static JobWorkerEngine NewEngine(
        FakeQueueStore store,
        RecordingPublisher publisher,
        IJobHandler handler,
        JobWorkerEngineOptions options) =>
        new(store, new JobHandlerCatalog([handler]), publisher, options);

    private sealed class DelegateHandler(
        string jobType,
        Func<JobContext, CancellationToken, Task<JobResult>> run) : IJobHandler
    {
        public string JobType { get; } = jobType;

        public Task<JobResult> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            run(context, cancellationToken);
    }

    private sealed class RecordingPublisher : IPlatformEventPublisher
    {
        public List<(string EventType, string? CompanyId, JsonElement Data)> Published { get; } = new();

        public int FailuresRemaining { get; set; }

        public Task PublishAsync(
            string eventType,
            string? companyId,
            JsonElement data,
            CancellationToken cancellationToken = default)
        {
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new InvalidOperationException("event publication failed");
            }

            Published.Add((eventType, companyId, data));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeQueueStore : IJobQueueStore
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, PlatformJobRecord> _jobs = new();
        private readonly HashSet<Guid> _cancelRequests = new();
        private readonly List<(Guid JobId, string Level, string Message)> _events = new();
        private readonly List<int> _progressUpdates = new();
        private readonly List<(Guid JobId, DateTimeOffset AvailableAt)> _reschedules = new();

        public JobLeaseRecoveryResult Recovery { get; set; } = JobLeaseRecoveryResult.Empty;

        public IReadOnlyList<(Guid JobId, string Level, string Message)> Events
        {
            get
            {
                lock (_gate) return _events.ToArray();
            }
        }

        public IReadOnlyList<int> ProgressUpdates
        {
            get
            {
                lock (_gate) return _progressUpdates.ToArray();
            }
        }

        public IReadOnlyList<(Guid JobId, DateTimeOffset AvailableAt)> Reschedules
        {
            get
            {
                lock (_gate) return _reschedules.ToArray();
            }
        }

        public PlatformJobRecord Seed(string jobType, int attemptsBeforeClaim = 0, int maxAttempts = 3, string? companyId = "C000001")
        {
            var now = DateTimeOffset.UtcNow;
            var record = new PlatformJobRecord(
                Guid.NewGuid(),
                companyId,
                jobType,
                string.Empty,
                JobStatuses.Queued,
                0,
                EmptyObject,
                null,
                null,
                attemptsBeforeClaim,
                maxAttempts,
                null,
                JobStateMachine.DefaultPriority,
                now.AddMinutes(-1),
                false,
                null,
                null,
                now,
                null,
                null);
            lock (_gate)
            {
                _jobs[record.Id] = record;
            }

            return record;
        }

        public PlatformJobRecord Get(Guid id)
        {
            lock (_gate) return _jobs[id];
        }

        public void RequestCancel(Guid id)
        {
            lock (_gate) _cancelRequests.Add(id);
        }

        public void MakeDue(Guid id)
        {
            lock (_gate) _jobs[id] = _jobs[id] with { AvailableAt = DateTimeOffset.UtcNow.AddSeconds(-1) };
        }

        public Task<PlatformJobRecord?> ClaimNextAsync(
            DateTimeOffset now,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var next = _jobs.Values
                    .Where(job => job.Status == JobStatuses.Queued && job.AvailableAt <= now)
                    .OrderBy(job => job.Priority)
                    .ThenBy(job => job.CreatedAt)
                    .FirstOrDefault();
                if (next is null)
                {
                    return Task.FromResult<PlatformJobRecord?>(null);
                }

                var claimed = next with
                {
                    Status = JobStatuses.Running,
                    Attempts = next.Attempts + 1,
                    StartedAt = now,
                    LeaseExpiresAt = now + leaseDuration,
                    Progress = 0,
                };
                _jobs[claimed.Id] = claimed;
                return Task.FromResult<PlatformJobRecord?>(claimed);
            }
        }

        public Task<bool> RenewLeaseAsync(
            Guid jobId,
            DateTimeOffset now,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (!_jobs.TryGetValue(jobId, out var job) || job.Status != JobStatuses.Running)
                {
                    return Task.FromResult(false);
                }

                _jobs[jobId] = job with { LeaseExpiresAt = now + leaseDuration };
                return Task.FromResult(true);
            }
        }

        public Task<bool> IsCancelRequestedAsync(Guid jobId, CancellationToken cancellationToken)
        {
            lock (_gate) return Task.FromResult(_cancelRequests.Contains(jobId));
        }

        public Task<int> ReportProgressAsync(Guid jobId, int percent, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (!_jobs.TryGetValue(jobId, out var job) || job.Status != JobStatuses.Running)
                {
                    return Task.FromResult(-1);
                }

                var applied = Math.Max(job.Progress, Math.Clamp(percent, 0, 100));
                _jobs[jobId] = job with { Progress = applied };
                _progressUpdates.Add(applied);
                return Task.FromResult(applied);
            }
        }

        public Task AddEventAsync(
            Guid jobId,
            string level,
            string message,
            JsonElement data,
            CancellationToken cancellationToken)
        {
            lock (_gate) _events.Add((jobId, level, message));
            return Task.CompletedTask;
        }

        public Task<PlatformJobRecord?> MarkSucceededAsync(Guid jobId, JsonElement? result, CancellationToken cancellationToken) =>
            Complete(jobId, job => job with
            {
                Status = JobStatuses.Succeeded,
                Progress = 100,
                Result = result,
                ErrorMessage = null,
                CompletedAt = DateTimeOffset.UtcNow,
            });

        public Task<PlatformJobRecord?> MarkFailedAsync(Guid jobId, string errorMessage, CancellationToken cancellationToken) =>
            Complete(jobId, job => job with
            {
                Status = JobStatuses.Failed,
                ErrorMessage = errorMessage,
                CompletedAt = DateTimeOffset.UtcNow,
            });

        public Task<PlatformJobRecord?> RescheduleAsync(
            Guid jobId,
            string errorMessage,
            DateTimeOffset availableAt,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (!_jobs.TryGetValue(jobId, out var job) || job.Status != JobStatuses.Running)
                {
                    return Task.FromResult<PlatformJobRecord?>(null);
                }

                var updated = job with
                {
                    Status = JobStatuses.Queued,
                    AvailableAt = availableAt,
                    ErrorMessage = errorMessage,
                    LeaseExpiresAt = null,
                };
                _jobs[jobId] = updated;
                _reschedules.Add((jobId, availableAt));
                return Task.FromResult<PlatformJobRecord?>(updated);
            }
        }

        public Task<PlatformJobRecord?> MarkCancelledAsync(Guid jobId, CancellationToken cancellationToken) =>
            Complete(jobId, job => job with
            {
                Status = JobStatuses.Cancelled,
                CompletedAt = DateTimeOffset.UtcNow,
            });

        public Task<JobLeaseRecoveryResult> RecoverExpiredLeasesAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult(Recovery);

        private Task<PlatformJobRecord?> Complete(Guid jobId, Func<PlatformJobRecord, PlatformJobRecord> transform)
        {
            lock (_gate)
            {
                if (!_jobs.TryGetValue(jobId, out var job) || job.Status != JobStatuses.Running)
                {
                    return Task.FromResult<PlatformJobRecord?>(null);
                }

                var updated = transform(job);
                _jobs[jobId] = updated;
                return Task.FromResult<PlatformJobRecord?>(updated);
            }
        }
    }
}
