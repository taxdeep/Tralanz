namespace Citus.Platform.Core.Jobs;

/// <summary>
/// Pure job state machine and retry/backoff rules for the job center.
/// Legal transitions:
/// queued -> running | cancelled
/// running -> succeeded | failed | queued (retryable failure) | cancelled
/// Terminal states (succeeded / failed / cancelled) never transition; a retry
/// of a terminal job is an explicit requeue performed by the API contract.
/// </summary>
public static class JobStateMachine
{
    public const int DefaultMaxAttempts = 3;
    public const int DefaultPriority = 100;

    public static readonly TimeSpan BaseRetryDelay = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(10);

    private static readonly HashSet<(string From, string To)> Transitions =
    [
        (JobStatuses.Queued, JobStatuses.Running),
        (JobStatuses.Queued, JobStatuses.Cancelled),
        (JobStatuses.Running, JobStatuses.Succeeded),
        (JobStatuses.Running, JobStatuses.Failed),
        (JobStatuses.Running, JobStatuses.Queued),
        (JobStatuses.Running, JobStatuses.Cancelled),
    ];

    public static bool CanTransition(string? from, string? to) =>
        from is not null && to is not null && Transitions.Contains((from, to));

    public static void EnsureTransition(string from, string to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException($"Job status transition '{from}' -> '{to}' is not allowed.");
        }
    }

    public static bool ShouldRetry(int attempts, int maxAttempts) =>
        attempts < Math.Max(1, maxAttempts);

    /// <summary>
    /// Backoff after the attempt that just failed: <c>min(10 minutes, 15s * 2^(attempts-1))</c>.
    /// attempts=1 -> 15s, 2 -> 30s, 3 -> 60s, 4 -> 120s, 5 -> 240s, 6 -> 480s, 7+ -> 600s.
    /// </summary>
    public static TimeSpan ComputeRetryDelay(int attempts)
    {
        if (attempts < 1)
        {
            attempts = 1;
        }

        var exponent = Math.Min(attempts - 1, 16);
        var seconds = BaseRetryDelay.TotalSeconds * Math.Pow(2, exponent);
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxRetryDelay.TotalSeconds));
    }

    public static DateTimeOffset NextAvailableAt(DateTimeOffset now, int attempts) =>
        now + ComputeRetryDelay(attempts);
}
