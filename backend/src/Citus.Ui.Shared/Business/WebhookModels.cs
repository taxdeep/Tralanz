namespace Citus.Ui.Shared.Business;

/// <summary>One selectable platform event on the webhook subscription form.</summary>
public sealed record WebhookEventOption(string Value, string Description);

/// <summary>
/// P2 platform event whitelist mirrored for the UI; the server remains
/// authoritative and rejects unknown values.
/// </summary>
public static class WebhookEventCatalogUi
{
    public static readonly IReadOnlyList<WebhookEventOption> All =
    [
        new("job.succeeded", "Background job succeeded"),
        new("job.failed", "Background job failed"),
        new("job.cancelled", "Background job cancelled"),
        new("import.completed", "Import batch completed"),
        new("import.failed", "Import batch failed"),
        new("custom_field_value.updated", "Customer/vendor custom field values saved"),
        new("webhook.test", "Manual test delivery"),
    ];

    public static string DisplayLabel(string? value) =>
        All.FirstOrDefault(option => string.Equals(option.Value, value, StringComparison.Ordinal))?.Value
        ?? (string.IsNullOrWhiteSpace(value) ? "—" : value);
}

public static class WebhookDeliveryStatusUi
{
    public const string Pending = "pending";
    public const string Failed = "failed";
    public const string Succeeded = "succeeded";
    public const string DeadLetter = "dead_letter";

    public static string DisplayLabel(string? status) => status switch
    {
        Pending => "Pending",
        Failed => "Retrying",
        Succeeded => "Succeeded",
        DeadLetter => "Dead letter",
        _ => string.IsNullOrWhiteSpace(status) ? "Unknown" : status,
    };

    public static string Color(string? status) => status switch
    {
        Pending => "blue",
        Failed => "orange",
        Succeeded => "green",
        DeadLetter => "red",
        _ => "default",
    };
}

public static class WebhookSubscriptionStatusUi
{
    public static string Resolve(bool isActive) => isActive ? "active" : "inactive";

    public static string DisplayLabel(string? status) => status switch
    {
        "active" => "Active",
        "inactive" => "Inactive",
        _ => "Unknown",
    };

    public static string Color(string? status) => status switch
    {
        "active" => "green",
        _ => "default",
    };
}

/// <summary>Wire summary of a webhook subscription. Secret is never listed.</summary>
public sealed record class WebhookSubscriptionSummary
{
    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    public string TargetUrl { get; init; } = string.Empty;

    public IReadOnlyList<string> EventTypes { get; init; } = Array.Empty<string>();

    public bool IsActive { get; init; }

    public string Description { get; init; } = string.Empty;

    public bool HasSecret { get; init; }

    public string SecretPrefix { get; init; } = string.Empty;

    public DateTimeOffset CreatedAt { get; init; }

    public string? CreatedByUserId { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public string? UpdatedByUserId { get; init; }

    /// <summary>
    /// Plaintext signing secret. Populated only by the create response and by
    /// an explicit secret-rotation update; never returned by list or logs.
    /// </summary>
    public string? Secret { get; init; }
}

public sealed record class WebhookSubscriptionCreated
{
    public WebhookSubscriptionSummary Subscription { get; init; } = new();

    public string Secret { get; init; } = string.Empty;
}

public sealed record class WebhookSubscriptionUpdated
{
    public WebhookSubscriptionSummary Subscription { get; init; } = new();

    public string? Secret { get; init; }
}

public sealed record class WebhookDeliverySummary
{
    public Guid Id { get; init; }

    public Guid SubscriptionId { get; init; }

    public Guid EventId { get; init; }

    public string EventType { get; init; } = string.Empty;

    public string Status { get; init; } = string.Empty;

    public int Attempts { get; init; }

    public DateTimeOffset NextAttemptAt { get; init; }

    public int? LastStatusCode { get; init; }

    public string? LastError { get; init; }

    public string? ResponseExcerpt { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }
}
