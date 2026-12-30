using System.Text.Json;

namespace Citus.Platform.Core.Jobs;

/// <summary>
/// Platform event sink invoked by the job worker when a job reaches a
/// terminal state (<c>job.succeeded</c> / <c>job.failed</c> / <c>job.cancelled</c>).
/// The P2.4 webhook outbox implements this boundary; until then the API
/// registers <see cref="NullPlatformEventPublisher"/>.
/// </summary>
public interface IPlatformEventPublisher
{
    Task PublishAsync(
        string eventType,
        string? companyId,
        JsonElement data,
        CancellationToken cancellationToken = default);
}

public sealed class NullPlatformEventPublisher : IPlatformEventPublisher
{
    public static NullPlatformEventPublisher Instance { get; } = new();

    public Task PublishAsync(
        string eventType,
        string? companyId,
        JsonElement data,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
}
