using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Citus.Ui.Shared.Business;
using Microsoft.Extensions.Logging;

namespace Citus.Business.Blazor.Services;

/// <summary>Payload for creating or updating a webhook subscription.</summary>
public sealed record class WebhookSubscriptionRequest(
    string Name,
    string TargetUrl,
    IReadOnlyList<string> EventTypes,
    bool IsActive,
    string Description,
    bool RotateSecret = false);

/// <summary>Outcome of a webhook management mutation with a user-displayable error.</summary>
public sealed record class WebhookMutationResult<T>(bool Succeeded, T? Data, string? ErrorMessage);

public sealed record class WebhookDeliveryPageResult(
    IReadOnlyList<WebhookDeliverySummary> Items,
    int Total);

/// <summary>
/// HTTP client for <c>/accounting/platform/webhooks</c>. List calls degrade
/// gracefully to empty results; mutations surface server validation messages.
/// </summary>
public sealed class WebhookClient(HttpClient httpClient, ILogger<WebhookClient> logger)
{
    public async Task<IReadOnlyList<WebhookSubscriptionSummary>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var rows = await httpClient.GetFromJsonAsync<WebhookSubscriptionSummary[]>(
                "accounting/platform/webhooks",
                cancellationToken);
            return rows ?? Array.Empty<WebhookSubscriptionSummary>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to read webhook subscriptions.");
            return Array.Empty<WebhookSubscriptionSummary>();
        }
    }

    public async Task<WebhookMutationResult<WebhookSubscriptionSummary>> CreateAsync(
        WebhookSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.PostAsJsonAsync(
                "accounting/platform/webhooks",
                request,
                cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var created = await response.Content.ReadFromJsonAsync<WebhookSubscriptionCreated>(cancellationToken);
                if (created is null)
                {
                    return new WebhookMutationResult<WebhookSubscriptionSummary>(
                        false,
                        null,
                        "The server returned an empty subscription response.");
                }

                return new WebhookMutationResult<WebhookSubscriptionSummary>(
                    true,
                    created.Subscription with { Secret = created.Secret },
                    null);
            }

            return new WebhookMutationResult<WebhookSubscriptionSummary>(
                false,
                null,
                await ReadErrorMessageAsync(response, cancellationToken)
                ?? $"Request failed with status code {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to create webhook subscription.");
            return new WebhookMutationResult<WebhookSubscriptionSummary>(false, null, "Unable to reach the server.");
        }
    }

    public async Task<WebhookMutationResult<WebhookSubscriptionSummary>> UpdateAsync(
        Guid id,
        WebhookSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.PutAsJsonAsync(
                $"accounting/platform/webhooks/{id:D}",
                request,
                cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var updated = await response.Content.ReadFromJsonAsync<WebhookSubscriptionUpdated>(cancellationToken);
                if (updated is null)
                {
                    return new WebhookMutationResult<WebhookSubscriptionSummary>(
                        false,
                        null,
                        "The server returned an empty subscription response.");
                }

                return new WebhookMutationResult<WebhookSubscriptionSummary>(
                    true,
                    updated.Subscription with { Secret = updated.Secret },
                    null);
            }

            return new WebhookMutationResult<WebhookSubscriptionSummary>(
                false,
                null,
                await ReadErrorMessageAsync(response, cancellationToken)
                ?? $"Request failed with status code {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to update webhook subscription {SubscriptionId}.", id);
            return new WebhookMutationResult<WebhookSubscriptionSummary>(false, null, "Unable to reach the server.");
        }
    }

    public async Task<WebhookMutationResult<bool>> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.DeleteAsync(
                $"accounting/platform/webhooks/{id:D}",
                cancellationToken);
            return response.IsSuccessStatusCode
                ? new WebhookMutationResult<bool>(true, true, null)
                : new WebhookMutationResult<bool>(
                    false,
                    false,
                    await ReadErrorMessageAsync(response, cancellationToken)
                    ?? $"Request failed with status code {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to delete webhook subscription {SubscriptionId}.", id);
            return new WebhookMutationResult<bool>(false, false, "Unable to reach the server.");
        }
    }

    public async Task<WebhookMutationResult<Guid>> TestAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.PostAsync(
                $"accounting/platform/webhooks/{id:D}/test",
                content: null,
                cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                using var document = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken),
                    cancellationToken: cancellationToken);
                if (document.RootElement.TryGetProperty("deliveryId", out var deliveryId) &&
                    deliveryId.TryGetGuid(out var parsed))
                {
                    return new WebhookMutationResult<Guid>(true, parsed, null);
                }

                return new WebhookMutationResult<Guid>(false, Guid.Empty, "The server returned no delivery id.");
            }

            return new WebhookMutationResult<Guid>(
                false,
                Guid.Empty,
                await ReadErrorMessageAsync(response, cancellationToken)
                ?? $"Request failed with status code {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to test webhook subscription {SubscriptionId}.", id);
            return new WebhookMutationResult<Guid>(false, Guid.Empty, "Unable to reach the server.");
        }
    }

    public async Task<WebhookDeliveryPageResult> ListDeliveriesAsync(
        Guid subscriptionId,
        string? status,
        int page = 1,
        int pageSize = 25,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var query = $"?page={page}&pageSize={pageSize}";
            if (!string.IsNullOrWhiteSpace(status))
            {
                query += $"&status={Uri.EscapeDataString(status)}";
            }

            using var response = await httpClient.GetAsync(
                $"accounting/platform/webhooks/{subscriptionId:D}/deliveries{query}",
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new WebhookDeliveryPageResult(Array.Empty<WebhookDeliverySummary>(), 0);
            }

            var items = await response.Content.ReadFromJsonAsync<WebhookDeliverySummary[]>(cancellationToken)
                ?? Array.Empty<WebhookDeliverySummary>();
            var total = response.Headers.TryGetValues("X-Total-Count", out var values) &&
                        int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : items.Length;
            return new WebhookDeliveryPageResult(items, total);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to read deliveries for subscription {SubscriptionId}.", subscriptionId);
            return new WebhookDeliveryPageResult(Array.Empty<WebhookDeliverySummary>(), 0);
        }
    }

    public async Task<WebhookMutationResult<WebhookDeliverySummary>> RetryDeliveryAsync(
        Guid deliveryId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.PostAsync(
                $"accounting/platform/webhooks/deliveries/{deliveryId:D}/retry",
                content: null,
                cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var delivery = await response.Content.ReadFromJsonAsync<WebhookDeliverySummary>(cancellationToken);
                return delivery is null
                    ? new WebhookMutationResult<WebhookDeliverySummary>(false, null, "The server returned an empty delivery response.")
                    : new WebhookMutationResult<WebhookDeliverySummary>(true, delivery, null);
            }

            return new WebhookMutationResult<WebhookDeliverySummary>(
                false,
                null,
                await ReadErrorMessageAsync(response, cancellationToken)
                ?? $"Request failed with status code {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to retry delivery {DeliveryId}.", deliveryId);
            return new WebhookMutationResult<WebhookDeliverySummary>(false, null, "Unable to reach the server.");
        }
    }

    private static async Task<string?> ReadErrorMessageAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in new[] { "message", "detail", "title" })
            {
                if (document.RootElement.TryGetProperty(property, out var value) &&
                    value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return value.GetString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }
}
