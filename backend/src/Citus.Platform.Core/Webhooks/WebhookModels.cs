using System.Text.Json;

namespace Citus.Platform.Core.Webhooks;

public static class WebhookDeliveryStatuses
{
    public const string Pending = "pending";
    public const string Failed = "failed";
    public const string Succeeded = "succeeded";
    public const string DeadLetter = "dead_letter";

    public static readonly IReadOnlyList<string> All = [Pending, Failed, Succeeded, DeadLetter];

    public static bool IsValid(string? status) =>
        !string.IsNullOrWhiteSpace(status) && All.Contains(status.Trim(), StringComparer.Ordinal);

    public static bool IsTerminal(string status) =>
        status is Succeeded or DeadLetter;
}

public enum WebhookSubscriptionWriteStatus
{
    Ok,
    ValidationFailed,
    DuplicateName,
    NotFound,
    HasPendingDeliveries,
}

public sealed class WebhookSubscriptionDraft
{
    public string? Name { get; init; }
    public string? TargetUrl { get; init; }
    public IReadOnlyList<string>? EventTypes { get; init; }
    public bool? IsActive { get; init; }
    public string? Description { get; init; }
    public bool RotateSecret { get; init; }
}

public sealed record WebhookSubscriptionCommand(
    string Name,
    string TargetUrl,
    string[] EventTypes,
    bool IsActive,
    string Description,
    bool RotateSecret);

public sealed record WebhookSubscriptionRecord(
    Guid Id,
    string CompanyId,
    string Name,
    string TargetUrl,
    string[] EventTypes,
    bool IsActive,
    string Description,
    bool HasSecret,
    string SecretPrefix,
    DateTimeOffset CreatedAt,
    string? CreatedByUserId,
    DateTimeOffset UpdatedAt,
    string? UpdatedByUserId);

public sealed record WebhookSubscriptionCreated(
    WebhookSubscriptionRecord Subscription,
    string Secret);

public sealed record WebhookSubscriptionWriteOutcome(
    WebhookSubscriptionWriteStatus Status,
    WebhookSubscriptionRecord? Subscription,
    string? Secret,
    string? Message);

public sealed record WebhookDeliveryRecord(
    Guid Id,
    string CompanyId,
    Guid SubscriptionId,
    Guid EventId,
    string EventType,
    string Status,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    int? LastStatusCode,
    string? LastError,
    string? ResponseExcerpt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt);

public sealed record WebhookDeliveryPage(
    IReadOnlyList<WebhookDeliveryRecord> Items,
    int Total);

public sealed record WebhookDueDelivery(
    WebhookDeliveryRecord Delivery,
    string TargetUrl,
    string Secret,
    JsonElement Payload,
    DateTimeOffset OccurredAt);

public sealed record WebhookDeliveryResult(
    string Status,
    int Attempts,
    DateTimeOffset? NextAttemptAt,
    int? LastStatusCode,
    string? LastError,
    string? ResponseExcerpt,
    DateTimeOffset? CompletedAt);

public sealed record WebhookHttpResponse(
    int? StatusCode,
    string? ResponseExcerpt,
    string? Error);

public enum WebhookRetryStatus
{
    Ok,
    NotFound,
    NotDeadLetter,
}

public sealed record WebhookRetryOutcome(
    WebhookRetryStatus Status,
    WebhookDeliveryRecord? Delivery,
    string? Message);

public interface IWebhookEventPublisher
{
    /// <summary>Inserts one outbox event and returns its id.</summary>
    Task<Guid> PublishOutboxAsync(
        string companyId,
        string eventType,
        JsonElement data,
        CancellationToken cancellationToken = default);
}

public interface IWebhookHttpClient
{
    Task<WebhookHttpResponse> PostAsync(
        Uri uri,
        IReadOnlyDictionary<string, string> headers,
        string rawBody,
        CancellationToken cancellationToken = default);
}
