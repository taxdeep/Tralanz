using System.Text.Json;

namespace Citus.Platform.Core.Webhooks;

/// <summary>
/// P2 platform event whitelist. Posting-engine business events are explicitly
/// out of scope for P2; only job lifecycle, import lifecycle, custom field
/// value updates and the webhook test event are emitted.
/// </summary>
public static class WebhookEventCatalog
{
    public const string JobSucceeded = "job.succeeded";
    public const string JobFailed = "job.failed";
    public const string JobCancelled = "job.cancelled";
    public const string ImportCompleted = "import.completed";
    public const string ImportFailed = "import.failed";
    public const string CustomFieldValueUpdated = "custom_field_value.updated";
    public const string WebhookTest = "webhook.test";

    public static readonly IReadOnlyList<string> All =
    [
        JobSucceeded,
        JobFailed,
        JobCancelled,
        ImportCompleted,
        ImportFailed,
        CustomFieldValueUpdated,
        WebhookTest,
    ];

    public static bool IsKnown(string? eventType) =>
        !string.IsNullOrWhiteSpace(eventType) &&
        All.Contains(eventType.Trim(), StringComparer.Ordinal);

    /// <summary>Normalizes a requested event list (trim/lower/dedupe/sort).</summary>
    public static bool TryNormalize(
        IEnumerable<string>? requested,
        out string[] normalized,
        out string? error)
    {
        normalized = [];
        error = null;
        if (requested is null)
        {
            error = "At least one event type is required.";
            return false;
        }

        var values = requested
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToArray();

        if (values.Length == 0)
        {
            error = "At least one event type is required.";
            return false;
        }

        var unknown = values.Where(v => !IsKnown(v)).ToArray();
        if (unknown.Length > 0)
        {
            error = $"Unknown event type(s): {string.Join(", ", unknown)}.";
            return false;
        }

        normalized = values;
        return true;
    }

    /// <summary>
    /// Builds the canonical outbox payload envelope:
    /// <c>{ id, type, companyId, occurredAt, data }</c>.
    /// </summary>
    public static JsonElement BuildEnvelope(
        Guid eventId,
        string eventType,
        string companyId,
        DateTimeOffset occurredAt,
        JsonElement data)
    {
        var envelope = new
        {
            id = eventId.ToString("D"),
            type = eventType,
            companyId,
            occurredAt = occurredAt.ToUniversalTime().ToString("O"),
            data = data.ValueKind == JsonValueKind.Undefined
                ? JsonSerializer.SerializeToElement(new { })
                : data,
        };
        return JsonSerializer.SerializeToElement(envelope);
    }
}
