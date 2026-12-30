using System.Security.Cryptography;

namespace Citus.Platform.Core.Webhooks;

public sealed record WebhookValidationOutcome(
    WebhookSubscriptionCommand? Command,
    string? Error);

/// <summary>
/// Server-side subscription validation: name/description bounds, event
/// whitelist, URL syntax and DNS/SSRF check (re-checked on every delivery).
/// </summary>
public sealed class WebhookSubscriptionWorkflow
{
    public const int MaxNameLength = 120;
    public const int MaxDescriptionLength = 500;

    private readonly WebhookUrlGuardOptions _options;
    private readonly IWebhookDnsResolver? _dnsResolver;

    public WebhookSubscriptionWorkflow(
        WebhookUrlGuardOptions options,
        IWebhookDnsResolver? dnsResolver = null)
    {
        _options = options ?? new WebhookUrlGuardOptions();
        _dnsResolver = dnsResolver;
    }

    public async Task<WebhookValidationOutcome> ValidateAsync(
        WebhookSubscriptionDraft? draft,
        bool isCreate,
        CancellationToken cancellationToken = default)
    {
        if (draft is null)
        {
            return new WebhookValidationOutcome(null, "Request body is required.");
        }

        var name = draft.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return new WebhookValidationOutcome(null, "Name is required.");
        }

        if (name.Length > MaxNameLength)
        {
            return new WebhookValidationOutcome(null, $"Name must be at most {MaxNameLength} characters.");
        }

        var description = draft.Description?.Trim() ?? string.Empty;
        if (description.Length > MaxDescriptionLength)
        {
            return new WebhookValidationOutcome(null, $"Description must be at most {MaxDescriptionLength} characters.");
        }

        var urlError = WebhookUrlGuard.ValidateSyntax(draft.TargetUrl, _options, out var uri);
        if (urlError is not null || uri is null)
        {
            return new WebhookValidationOutcome(null, urlError);
        }

        if (_dnsResolver is not null)
        {
            var networkError = await WebhookUrlGuard.ValidateResolvedAsync(
                uri,
                _options,
                _dnsResolver,
                cancellationToken);
            if (networkError is not null)
            {
                return new WebhookValidationOutcome(null, networkError);
            }
        }

        if (!WebhookEventCatalog.TryNormalize(draft.EventTypes, out var events, out var eventError))
        {
            return new WebhookValidationOutcome(null, eventError);
        }

        return new WebhookValidationOutcome(
            new WebhookSubscriptionCommand(
                name,
                uri.ToString(),
                events,
                draft.IsActive ?? true,
                description,
                isCreate || draft.RotateSecret),
            null);
    }

    /// <summary>32-byte random secret, Base64URL encoded, shown exactly once.</summary>
    public static string GenerateSecret()
    {
        var random = RandomNumberGenerator.GetBytes(32);
        return "whsec_" + Convert.ToBase64String(random)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>Non-sensitive prefix returned in list/detail responses.</summary>
    public static string SecretPrefix(string secret) =>
        secret.Length <= 10 ? secret : secret[..10] + "…";
}
