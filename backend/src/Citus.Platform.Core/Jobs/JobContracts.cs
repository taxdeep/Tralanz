using System.Text.Json;
using System.Text.RegularExpressions;

namespace Citus.Platform.Core.Jobs;

/// <summary>Platform event types emitted when a job reaches a terminal state.</summary>
public static class JobEventTypes
{
    public const string Succeeded = "job.succeeded";
    public const string Failed = "job.failed";
    public const string Cancelled = "job.cancelled";
}

public static class JobEventLevels
{
    public const string Info = "info";
    public const string Warning = "warning";
    public const string Error = "error";
}

/// <summary>Result returned by a job handler. Returning a failure is retryable.</summary>
public sealed record class JobResult
{
    public bool Succeeded { get; init; }

    public string? ErrorMessage { get; init; }

    public JsonElement? Result { get; init; }

    public static JobResult Success(JsonElement? result = null) =>
        new() { Succeeded = true, Result = result };

    public static JobResult Failure(string errorMessage) =>
        new()
        {
            Succeeded = false,
            ErrorMessage = string.IsNullOrWhiteSpace(errorMessage)
                ? "Job handler reported a failure."
                : errorMessage,
        };
}

/// <summary>Thrown by a handler for an error that must not be retried.</summary>
public sealed class JobPermanentException(string message) : Exception(message);

public interface IJobHandler
{
    string JobType { get; }

    Task<JobResult> ExecuteAsync(JobContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Execution context handed to an <see cref="IJobHandler"/>. Progress and
/// event callbacks are supplied by the worker engine; absent callbacks make
/// the methods no-ops (useful for direct handler unit tests).
/// </summary>
public sealed class JobContext
{
    private readonly Func<int, string?, CancellationToken, Task>? _reportProgress;
    private readonly Func<string, string, JsonElement?, CancellationToken, Task>? _writeEvent;

    public JobContext(
        Guid jobId,
        string? companyId,
        string jobType,
        JsonElement payload,
        int attempt,
        int maxAttempts,
        string? idempotencyKey = null,
        Func<int, string?, CancellationToken, Task>? reportProgress = null,
        Func<string, string, JsonElement?, CancellationToken, Task>? writeEvent = null)
    {
        JobId = jobId;
        CompanyId = string.IsNullOrWhiteSpace(companyId) ? null : companyId;
        JobType = jobType;
        Payload = payload;
        Attempt = attempt;
        MaxAttempts = maxAttempts;
        IdempotencyKey = idempotencyKey;
        _reportProgress = reportProgress;
        _writeEvent = writeEvent;
    }

    public Guid JobId { get; }

    public string? CompanyId { get; }

    public string JobType { get; }

    public JsonElement Payload { get; }

    public int Attempt { get; }

    public int MaxAttempts { get; }

    public string? IdempotencyKey { get; }

    public Task ReportProgressAsync(int percent, string? message = null, CancellationToken cancellationToken = default)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        return _reportProgress is null
            ? Task.CompletedTask
            : _reportProgress(clamped, message, cancellationToken);
    }

    public Task EventAsync(
        string message,
        JsonElement? data = null,
        string level = JobEventLevels.Info,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("Event message is required.", nameof(message));
        }

        var normalizedLevel = string.IsNullOrWhiteSpace(level) ? JobEventLevels.Info : level.Trim().ToLowerInvariant();
        return _writeEvent is null
            ? Task.CompletedTask
            : _writeEvent(normalizedLevel, message.Trim(), data, cancellationToken);
    }
}

/// <summary>
/// DI-resolved registry of job handlers. Construction fails fast when two
/// handlers claim the same job type or a job type is blank/malformed.
/// </summary>
public sealed class JobHandlerCatalog
{
    public const string JobTypePattern = "^[a-z][a-z0-9_.-]{0,99}$";

    private readonly Dictionary<string, IJobHandler> _handlers;

    public JobHandlerCatalog(IEnumerable<IJobHandler> handlers)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        _handlers = new Dictionary<string, IJobHandler>(StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            if (handler is null)
            {
                continue;
            }

            var jobType = handler.JobType?.Trim().ToLowerInvariant() ?? string.Empty;
            if (jobType.Length == 0 || !Regex.IsMatch(jobType, JobTypePattern))
            {
                throw new InvalidOperationException(
                    $"Job handler '{handler.GetType().Name}' declares invalid job type '{handler.JobType}'. " +
                    $"Job types must match {JobTypePattern}.");
            }

            if (!_handlers.TryAdd(jobType, handler))
            {
                throw new InvalidOperationException(
                    $"Duplicate job handler registration for job type '{jobType}' " +
                    $"({_handlers[jobType].GetType().Name} and {handler.GetType().Name}).");
            }
        }
    }

    public IReadOnlyCollection<string> JobTypes => _handlers.Keys;

    public bool TryGetHandler(string? jobType, out IJobHandler handler)
    {
        var key = jobType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (_handlers.TryGetValue(key, out var found))
        {
            handler = found;
            return true;
        }

        handler = null!;
        return false;
    }

    public bool IsRegistered(string? jobType) => TryGetHandler(jobType, out _);
}
