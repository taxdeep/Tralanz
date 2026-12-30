using Citus.Platform.Core.Webhooks;
using Microsoft.Extensions.Options;

namespace Citus.Accounting.Api.BackgroundServices;

/// <summary>
/// Runs the P2.4 webhook dispatcher inside the Accounting API process:
/// <see cref="WebhookDispatcherOptions.MaxConcurrency"/> claim/dispatch loops
/// poll due deliveries every <see cref="WebhookDispatcherOptions.PollIntervalMilliseconds"/>.
/// </summary>
public sealed class WebhookDispatcherService : BackgroundService
{
    private readonly WebhookDispatcherEngine _engine;
    private readonly WebhookDispatcherOptions _options;
    private readonly ILogger<WebhookDispatcherService> _logger;

    public WebhookDispatcherService(
        WebhookDispatcherEngine engine,
        IOptions<WebhookDispatcherOptions> options,
        ILogger<WebhookDispatcherService> logger)
    {
        _engine = engine;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.WorkerEnabled)
        {
            _logger.LogInformation("Webhook dispatcher is disabled (Platform:Webhooks:WorkerEnabled=false).");
            return;
        }

        var concurrency = Math.Clamp(_options.MaxConcurrency, 1, 16);
        var interval = TimeSpan.FromMilliseconds(Math.Max(200, _options.PollIntervalMilliseconds));
        var batchSize = Math.Clamp(_options.BatchSize, 1, 100);
        var shutdownTimeout = TimeSpan.FromSeconds(Math.Max(1, _options.ShutdownTimeoutSeconds));

        _logger.LogInformation(
            "Webhook dispatcher started with {Concurrency} slot(s) and {IntervalMs}ms poll.",
            concurrency,
            interval.TotalMilliseconds);

        using var internalCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var loops = Enumerable.Range(0, concurrency)
            .Select(slot => DispatchLoopAsync(slot, interval, batchSize, internalCts.Token))
            .ToArray();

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
            _logger.LogWarning("Webhook dispatcher shutdown timed out; in-flight deliveries remain pending.");
            return;
        }

        try
        {
            await all;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Webhook dispatcher loop ended with an error during shutdown.");
        }

        _logger.LogInformation("Webhook dispatcher stopped.");
    }

    private async Task DispatchLoopAsync(
        int slot,
        TimeSpan interval,
        int batchSize,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, cancellationToken);
                var processed = await _engine.ProcessDueAsync(batchSize, cancellationToken);
                if (processed > 0)
                {
                    _logger.LogDebug("Webhook dispatcher slot {Slot} processed {Count} delivery(ies).", slot, processed);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Webhook dispatcher slot {Slot} failed.", slot);
            }
        }
    }
}
