using System.Text.Json;

namespace Citus.Platform.Core.Webhooks;

/// <summary>
/// Dispatcher core: claims due deliveries, re-validates SSRF on every attempt,
/// signs the canonical outbox envelope with HMAC-SHA256, sends via
/// <see cref="IWebhookHttpClient"/> (redirects disabled) and records the
/// retry / dead-letter / success outcome. Concurrency is owned by the host.
/// </summary>
public sealed class WebhookDispatcherEngine
{
    public const int MaxResponseExcerptLength = 4096;
    public const int MaxErrorLength = 1000;

    private readonly IWebhookStore _store;
    private readonly IWebhookHttpClient _http;
    private readonly WebhookUrlGuardOptions _options;
    private readonly IWebhookDnsResolver _dns;

    public WebhookDispatcherEngine(
        IWebhookStore store,
        IWebhookHttpClient http,
        WebhookUrlGuardOptions options,
        IWebhookDnsResolver dns)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _options = options ?? new WebhookUrlGuardOptions();
        _dns = dns ?? throw new ArgumentNullException(nameof(dns));
    }

    public async Task<int> ProcessDueAsync(
        int batchSize = 20,
        CancellationToken cancellationToken = default)
    {
        var due = await _store.ClaimDueDeliveriesAsync(Math.Clamp(batchSize, 1, 100), cancellationToken);
        foreach (var item in due)
        {
            await ProcessOneAsync(item, cancellationToken);
        }

        return due.Count;
    }

    public async Task ProcessOneAsync(
        WebhookDueDelivery item,
        CancellationToken cancellationToken = default)
    {
        var delivery = item.Delivery;
        var attempts = delivery.Attempts + 1;
        var now = DateTimeOffset.UtcNow;

        string? guardError;
        try
        {
            var uri = new Uri(item.TargetUrl, UriKind.Absolute);
            guardError = await WebhookUrlGuard.ValidateResolvedAsync(uri, _options, _dns, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            guardError = $"Target URL could not be validated: {ex.Message}";
        }

        if (guardError is not null)
        {
            await _store.SaveDeliveryResultAsync(
                delivery.Id,
                new WebhookDeliveryResult(
                    WebhookDeliveryStatuses.DeadLetter,
                    attempts,
                    null,
                    null,
                    Truncate(guardError, MaxErrorLength),
                    null,
                    null),
                cancellationToken);
            return;
        }

        var rawBody = item.Payload.GetRawText();
        var timestamp = now.ToUnixTimeSeconds();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = "application/json",
            ["X-Tralanz-Event-Id"] = delivery.EventId.ToString("D"),
            ["X-Tralanz-Event-Type"] = delivery.EventType,
            ["X-Tralanz-Delivery-Id"] = delivery.Id.ToString("D"),
            ["X-Tralanz-Timestamp"] = timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [WebhookSignature.HeaderName] = WebhookSignature.BuildHeader(item.Secret, timestamp, rawBody),
        };

        WebhookHttpResponse response;
        try
        {
            response = await _http.PostAsync(
                new Uri(item.TargetUrl, UriKind.Absolute),
                headers,
                rawBody,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            response = new WebhookHttpResponse(null, null, ex.Message);
        }

        var result = BuildAttemptResult(attempts, response, DateTimeOffset.UtcNow);
        await _store.SaveDeliveryResultAsync(delivery.Id, result, cancellationToken);
    }

    public static WebhookDeliveryResult BuildAttemptResult(
        int attempts,
        WebhookHttpResponse response,
        DateTimeOffset now)
    {
        if (response.Error is not null)
        {
            var (status, delay) = WebhookRetryPolicy.Classify(attempts, null, networkError: true);
            return new WebhookDeliveryResult(
                status,
                attempts,
                delay.HasValue ? now.Add(delay.Value) : null,
                null,
                Truncate(response.Error, MaxErrorLength),
                null,
                status == WebhookDeliveryStatuses.Succeeded ? now : null);
        }

        var code = response.StatusCode ?? 0;
        var (outcomeStatus, nextDelay) = WebhookRetryPolicy.Classify(attempts, code, networkError: false);
        var excerpt = Truncate(response.ResponseExcerpt, MaxResponseExcerptLength);
        var error = outcomeStatus == WebhookDeliveryStatuses.Succeeded
            ? null
            : Truncate($"HTTP {code}{(code >= 300 && code < 400 ? " (redirects are not followed)" : string.Empty)}", MaxErrorLength);

        return new WebhookDeliveryResult(
            outcomeStatus,
            attempts,
            nextDelay.HasValue ? now.Add(nextDelay.Value) : null,
            response.StatusCode,
            error,
            excerpt,
            outcomeStatus == WebhookDeliveryStatuses.Succeeded ? now : null);
    }

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? null : (value.Length <= max ? value : value[..max]);
}
