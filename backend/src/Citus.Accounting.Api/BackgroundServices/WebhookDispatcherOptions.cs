namespace Citus.Accounting.Api.BackgroundServices;

/// <summary>Configuration for the P2.4 webhook dispatcher hosted service.</summary>
public sealed class WebhookDispatcherOptions
{
    public const string SectionName = "Platform:Webhooks";

    public bool WorkerEnabled { get; set; } = true;

    public int MaxConcurrency { get; set; } = 4;

    public int PollIntervalMilliseconds { get; set; } = 5000;

    public int BatchSize { get; set; } = 20;

    public int ShutdownTimeoutSeconds { get; set; } = 15;
}
