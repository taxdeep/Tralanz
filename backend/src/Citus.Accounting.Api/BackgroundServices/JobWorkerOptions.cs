namespace Citus.Accounting.Api.BackgroundServices;

/// <summary>
/// Configuration for the P2.2 job worker hosted service, bound from the
/// <c>Platform:Jobs</c> configuration section.
/// </summary>
public sealed class JobWorkerOptions
{
    public const string SectionName = "Platform:Jobs";

    /// <summary>Number of concurrent job slots inside this API process (default 2).</summary>
    public int MaxConcurrency { get; set; } = 2;

    /// <summary>
    /// Allows disabling the worker without removing the hosted-service
    /// registration (used by DB-less host tests and for soft rollback).
    /// </summary>
    public bool WorkerEnabled { get; set; } = true;

    public int IdlePollIntervalMilliseconds { get; set; } = 1000;

    public int LeaseSweepIntervalMilliseconds { get; set; } = 30_000;

    public int HeartbeatIntervalMilliseconds { get; set; } = 30_000;

    public int CancellationPollIntervalMilliseconds { get; set; } = 1000;

    public int LeaseDurationMinutes { get; set; } = 15;

    /// <summary>Graceful shutdown wait for in-flight jobs before lease recovery takes over.</summary>
    public int ShutdownTimeoutSeconds { get; set; } = 30;
}
