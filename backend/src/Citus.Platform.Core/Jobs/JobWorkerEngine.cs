using System.Text.Json;

namespace Citus.Platform.Core.Jobs;

public sealed class JobWorkerEngineOptions
{
    public static JobWorkerEngineOptions Default { get; } = new();

    /// <summary>How long a claimed job stays leased before another worker may reclaim it.</summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>How often the running job refreshes its lease.</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the worker polls the database cancellation flag.</summary>
    public TimeSpan CancellationPollInterval { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// Stateless execution engine for one claimed job at a time (the hosted
/// service controls concurrency). Claims via <see cref="IJobQueueStore"/>,
/// runs the registered handler with lease heartbeat and cancellation polling,
/// applies the state machine and publishes terminal platform events.
/// </summary>
public sealed class JobWorkerEngine
{
    private const int MaxErrorLength = 2000;
    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new Dictionary<string, object?>());

    private readonly IJobQueueStore _store;
    private readonly JobHandlerCatalog _catalog;
    private readonly IPlatformEventPublisher _events;
    private readonly JobWorkerEngineOptions _options;
    private readonly TimeProvider _time;
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    public JobWorkerEngine(
        IJobQueueStore store,
        JobHandlerCatalog catalog,
        IPlatformEventPublisher events,
        JobWorkerEngineOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _catalog = catalog;
        _events = events;
        _options = options ?? JobWorkerEngineOptions.Default;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Claims and runs at most one due job. Returns <see cref="JobRunResult.Idle"/>
    /// when nothing is claimable.
    /// </summary>
    public async Task<JobRunResult> ProcessNextAsync(CancellationToken stoppingToken)
    {
        var now = _time.GetUtcNow();
        var job = await _store.ClaimNextAsync(now, _options.LeaseDuration, stoppingToken);
        return job is null
            ? JobRunResult.Idle
            : await RunClaimedAsync(job, stoppingToken);
    }

    /// <summary>
    /// Requeues (or fails at max attempts) jobs whose lease expired because a
    /// worker crashed or shut down. Publishes <c>job.failed</c> for jobs that
    /// exhausted their attempts.
    /// </summary>
    public async Task<JobLeaseRecoveryResult> RecoverExpiredLeasesAsync(CancellationToken cancellationToken = default)
    {
        var result = await _store.RecoverExpiredLeasesAsync(_time.GetUtcNow(), cancellationToken);
        foreach (var job in result.Failed)
        {
            await PublishTerminalAsync(JobEventTypes.Failed, job, null, cancellationToken);
        }

        return result;
    }

    private async Task<JobRunResult> RunClaimedAsync(PlatformJobRecord job, CancellationToken stoppingToken)
    {
        if (!_catalog.TryGetHandler(job.JobType, out var handler))
        {
            return await FailAsync(
                job,
                $"No handler is registered for job type '{job.JobType}'.",
                CancellationToken.None);
        }

        // The handler token is deliberately NOT linked to the host stopping
        // token: on shutdown in-flight jobs get the graceful window owned by
        // the hosted service and are expected to finish normally; anything
        // still running when the process exits is recovered by lease expiry.
        using var cancelCts = new CancellationTokenSource();
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var cancelSignal = new CancelSignal();
        var pollTask = PollCancellationAsync(job.Id, cancelCts, cancelSignal, loopCts.Token);
        var heartbeatTask = HeartbeatAsync(job.Id, loopCts.Token);

        var context = new JobContext(
            job.Id,
            job.CompanyId,
            job.JobType,
            job.Payload,
            job.Attempts,
            job.MaxAttempts,
            job.IdempotencyKey,
            reportProgress: async (percent, message, cancellationToken) =>
            {
                await _store.ReportProgressAsync(job.Id, percent, cancellationToken);
                if (!string.IsNullOrWhiteSpace(message))
                {
                    var data = JsonSerializer.SerializeToElement(new { progress = percent }, _json);
                    await _store.AddEventAsync(job.Id, JobEventLevels.Info, message!.Trim(), data, cancellationToken);
                }
            },
            writeEvent: (level, message, data, cancellationToken) =>
                _store.AddEventAsync(job.Id, level, message, data ?? EmptyObject, cancellationToken));

        JobResult? result = null;
        Exception? failure = null;
        try
        {
            result = await handler.ExecuteAsync(context, cancelCts.Token);
        }
        catch (OperationCanceledException) when (cancelCts.IsCancellationRequested)
        {
            // Cancellation is classified below (shutdown vs. cancellation request).
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        await loopCts.CancelAsync();
        await StopLoopAsync(pollTask, heartbeatTask);

        if (!cancelSignal.Observed)
        {
            // Catch a cancellation request that landed after the last poll tick
            // (or during a very short execution).
            try
            {
                if (await _store.IsCancelRequestedAsync(job.Id, CancellationToken.None))
                {
                    cancelSignal.Mark();
                }
            }
            catch
            {
                // A transient read failure must not mask the handler result.
            }
        }

        if (cancelSignal.Observed)
        {
            var cancelled = await _store.MarkCancelledAsync(job.Id, CancellationToken.None);
            if (cancelled is not null)
            {
                await PublishTerminalAsync(JobEventTypes.Cancelled, cancelled, null, CancellationToken.None);
            }

            return new JobRunResult(JobRunOutcome.Cancelled, job.Id, null);
        }

        if (failure is not null && stoppingToken.IsCancellationRequested)
        {
            // The host started shutting down while the handler was running; do
            // not record a possibly shutdown-induced exception as a job failure.
            // Leaving the row 'running' lets lease recovery retry it.
            return new JobRunResult(JobRunOutcome.Interrupted, job.Id, null);
        }

        if (failure is JobPermanentException permanent)
        {
            return await FailAsync(job, permanent.Message, CancellationToken.None);
        }

        if (failure is not null)
        {
            return await HandleRetryableFailureAsync(job, Describe(failure), CancellationToken.None);
        }

        if (result is null)
        {
            return await HandleRetryableFailureAsync(job, "Job handler returned no result.", CancellationToken.None);
        }

        if (!result.Succeeded)
        {
            return await HandleRetryableFailureAsync(
                job,
                result.ErrorMessage ?? "Job handler reported a failure.",
                CancellationToken.None);
        }

        var succeeded = await _store.MarkSucceededAsync(job.Id, result.Result, CancellationToken.None);
        if (succeeded is not null)
        {
            await PublishTerminalAsync(JobEventTypes.Succeeded, succeeded, result.Result, CancellationToken.None);
        }

        return new JobRunResult(JobRunOutcome.Succeeded, job.Id, null);
    }

    private async Task<JobRunResult> HandleRetryableFailureAsync(
        PlatformJobRecord job,
        string message,
        CancellationToken cancellationToken)
    {
        if (JobStateMachine.ShouldRetry(job.Attempts, job.MaxAttempts))
        {
            var delay = JobStateMachine.ComputeRetryDelay(job.Attempts);
            var availableAt = _time.GetUtcNow() + delay;
            await _store.RescheduleAsync(job.Id, Truncate(message), availableAt, cancellationToken);
            return new JobRunResult(JobRunOutcome.RetryScheduled, job.Id, Truncate(message));
        }

        return await FailAsync(job, message, cancellationToken);
    }

    private async Task<JobRunResult> FailAsync(PlatformJobRecord job, string message, CancellationToken cancellationToken)
    {
        var truncated = Truncate(message);
        var failed = await _store.MarkFailedAsync(job.Id, truncated, cancellationToken);
        if (failed is not null)
        {
            await PublishTerminalAsync(JobEventTypes.Failed, failed, null, cancellationToken);
        }

        return new JobRunResult(JobRunOutcome.Failed, job.Id, truncated);
    }

    private async Task PollCancellationAsync(
        Guid jobId,
        CancellationTokenSource cancelCts,
        CancelSignal signal,
        CancellationToken loopToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_options.CancellationPollInterval, _time);
            while (await timer.WaitForNextTickAsync(loopToken))
            {
                bool requested;
                try
                {
                    requested = await _store.IsCancelRequestedAsync(jobId, loopToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    continue;
                }

                if (requested)
                {
                    signal.Mark();
                    cancelCts.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HeartbeatAsync(Guid jobId, CancellationToken loopToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_options.HeartbeatInterval, _time);
            while (await timer.WaitForNextTickAsync(loopToken))
            {
                try
                {
                    await _store.RenewLeaseAsync(jobId, _time.GetUtcNow(), _options.LeaseDuration, loopToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    // Transient renewal failure: the next tick retries.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task PublishTerminalAsync(
        string eventType,
        PlatformJobRecord job,
        JsonElement? result,
        CancellationToken cancellationToken)
    {
        var data = JsonSerializer.SerializeToElement(
            new
            {
                jobId = job.Id,
                jobType = job.JobType,
                status = job.Status,
                attempts = job.Attempts,
                errorMessage = job.ErrorMessage,
                result,
            },
            _json);
        try
        {
            await _events.PublishAsync(eventType, job.CompanyId, data, cancellationToken);
        }
        catch
        {
            // Event publication is best-effort and must never undo the state transition.
        }
    }

    private static async Task StopLoopAsync(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            // Loop tasks swallow their own cancellation; defensive only.
        }
    }

    private static string Describe(Exception exception) =>
        string.IsNullOrWhiteSpace(exception.Message) ? exception.GetType().Name : exception.Message;

    private static string Truncate(string message)
    {
        var normalized = string.IsNullOrWhiteSpace(message) ? "Job failed." : message.Trim();
        return normalized.Length <= MaxErrorLength ? normalized : normalized[..MaxErrorLength];
    }

    private sealed class CancelSignal
    {
        private int _observed;

        public bool Observed => Volatile.Read(ref _observed) == 1;

        public void Mark() => Interlocked.Exchange(ref _observed, 1);
    }
}
