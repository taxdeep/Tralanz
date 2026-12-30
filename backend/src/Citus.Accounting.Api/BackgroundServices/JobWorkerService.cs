using Citus.Platform.Core.Jobs;
using Microsoft.Extensions.Options;

namespace Citus.Accounting.Api.BackgroundServices;

/// <summary>
/// Runs the persistent job queue inside the Accounting API process:
/// <see cref="JobWorkerOptions.MaxConcurrency"/> claim loops plus one lease
/// sweep loop. On shutdown it stops claiming, gives in-flight jobs up to
/// <see cref="JobWorkerOptions.ShutdownTimeoutSeconds"/> to finish, then
/// returns; anything still running is recovered by lease expiry.
/// </summary>
public sealed class JobWorkerService : BackgroundService
{
    private readonly JobWorkerEngine _engine;
    private readonly JobWorkerOptions _options;
    private readonly ILogger<JobWorkerService> _logger;

    public JobWorkerService(
        JobWorkerEngine engine,
        IOptions<JobWorkerOptions> options,
        ILogger<JobWorkerService> logger)
    {
        _engine = engine;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.WorkerEnabled)
        {
            _logger.LogInformation("Job worker is disabled (Platform:Jobs:WorkerEnabled=false).");
            return;
        }

        var concurrency = Math.Clamp(_options.MaxConcurrency, 1, 16);
        var idleDelay = TimeSpan.FromMilliseconds(Math.Max(50, _options.IdlePollIntervalMilliseconds));
        var sweepDelay = TimeSpan.FromMilliseconds(Math.Max(200, _options.LeaseSweepIntervalMilliseconds));
        var shutdownTimeout = TimeSpan.FromSeconds(Math.Max(1, _options.ShutdownTimeoutSeconds));

        _logger.LogInformation("Job worker started with {Concurrency} concurrent slot(s).", concurrency);

        using var internalCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var loops = new List<Task>(concurrency + 1)
        {
            SweepLoopAsync(sweepDelay, internalCts.Token),
        };
        for (var slot = 0; slot < concurrency; slot++)
        {
            loops.Add(WorkerLoopAsync(slot, idleDelay, internalCts.Token));
        }

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Normal host shutdown.
        }

        await internalCts.CancelAsync();

        var all = Task.WhenAll(loops);
        var finished = await Task.WhenAny(all, Task.Delay(shutdownTimeout, CancellationToken.None));
        if (finished != all)
        {
            _logger.LogWarning(
                "Job worker shutdown timed out after {Seconds}s; unfinished jobs stay leased and will be recovered after lease expiry.",
                shutdownTimeout.TotalSeconds);
            return;
        }

        try
        {
            await all;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Job worker loop ended with an error during shutdown.");
        }

        _logger.LogInformation("Job worker stopped.");
    }

    private async Task WorkerLoopAsync(int slot, TimeSpan idleDelay, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            JobRunResult outcome;
            try
            {
                outcome = await _engine.ProcessNextAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Job worker slot {Slot} failed while claiming or running a job.", slot);
                if (!await DelayAsync(idleDelay, cancellationToken))
                {
                    break;
                }

                continue;
            }

            if (outcome.Outcome == JobRunOutcome.Idle && !await DelayAsync(idleDelay, cancellationToken))
            {
                break;
            }
        }
    }

    private async Task SweepLoopAsync(TimeSpan sweepDelay, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!await DelayAsync(sweepDelay, cancellationToken))
            {
                break;
            }

            try
            {
                var recovered = await _engine.RecoverExpiredLeasesAsync(cancellationToken);
                if (recovered.Requeued > 0 || recovered.Failed.Count > 0)
                {
                    _logger.LogWarning(
                        "Recovered {Requeued} expired job lease(s) and failed {Failed} job(s) that exhausted attempts.",
                        recovered.Requeued,
                        recovered.Failed.Count);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Job lease sweep failed.");
            }
        }
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
