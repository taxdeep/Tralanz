namespace Citus.Platform.Core.Jobs;

/// <summary>Job lifecycle statuses persisted in <c>platform_jobs.status</c>.</summary>
public static class JobStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static readonly IReadOnlyList<string> All = [Queued, Running, Succeeded, Failed, Cancelled];

    public static bool IsKnown(string? status) =>
        status is Queued or Running or Succeeded or Failed or Cancelled;

    public static bool IsTerminal(string? status) =>
        status is Succeeded or Failed or Cancelled;

    public static bool IsActive(string? status) =>
        status is Queued or Running;

    public static bool IsRetryable(string? status) =>
        status is Failed or Cancelled;
}
