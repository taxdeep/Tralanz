using System.Text.Json;

namespace Citus.Platform.Core.Webhooks;

/// <summary>
/// Persistence boundary for P2.4 webhook subscriptions, outbox events and
/// delivery ledger. All operations are scoped to a company id (except the
/// dispatcher's due-claim/result methods which run across tenants).
/// </summary>
public interface IWebhookStore : IWebhookEventPublisher
{
    Task<IReadOnlyList<WebhookSubscriptionRecord>> ListSubscriptionsAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    Task<WebhookSubscriptionRecord?> GetSubscriptionAsync(
        string companyId,
        Guid id,
        CancellationToken cancellationToken = default);

    Task<WebhookSubscriptionWriteOutcome> CreateSubscriptionAsync(
        string companyId,
        string? actorUserId,
        WebhookSubscriptionCommand command,
        CancellationToken cancellationToken = default);

    Task<WebhookSubscriptionWriteOutcome> UpdateSubscriptionAsync(
        string companyId,
        Guid id,
        string? actorUserId,
        WebhookSubscriptionCommand command,
        CancellationToken cancellationToken = default);

    Task<WebhookSubscriptionWriteOutcome> DeleteSubscriptionAsync(
        string companyId,
        Guid id,
        string? actorUserId,
        CancellationToken cancellationToken = default);

    /// <summary>Inserts a <c>webhook.test</c> outbox event and one delivery.</summary>
    Task<Guid?> CreateTestDeliveryAsync(
        string companyId,
        Guid subscriptionId,
        string? actorUserId,
        CancellationToken cancellationToken = default);

    Task<WebhookDeliveryPage> ListDeliveriesAsync(
        string companyId,
        Guid subscriptionId,
        string? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);

    Task<WebhookRetryOutcome> RetryDeliveryAsync(
        string companyId,
        Guid deliveryId,
        string? actorUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fans out unfanned outbox events to matching active subscriptions and
    /// claims up to <paramref name="limit"/> due deliveries with
    /// <c>FOR UPDATE SKIP LOCKED</c>.
    /// </summary>
    Task<IReadOnlyList<WebhookDueDelivery>> ClaimDueDeliveriesAsync(
        int limit,
        CancellationToken cancellationToken = default);

    Task SaveDeliveryResultAsync(
        Guid deliveryId,
        WebhookDeliveryResult result,
        CancellationToken cancellationToken = default);
}
