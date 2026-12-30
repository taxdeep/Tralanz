namespace Citus.Platform.Core.Webhooks;

/// <summary>
/// Fixed retry backoff [1m, 5m, 30m, 2h, 6h]. After 5 retries the delivery
/// moves to <c>dead_letter</c>. Non-transient 4xx (and redirects, which are
/// never followed) dead-letter immediately.
/// </summary>
public static class WebhookRetryPolicy
{
    public static readonly TimeSpan[] Backoffs =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(2),
        TimeSpan.FromHours(6),
    ];

    public const int MaxRetries = 5;

    public static bool IsRetryableStatus(int statusCode) =>
        statusCode == 408 ||
        statusCode == 425 ||
        statusCode == 429 ||
        statusCode >= 500;

    /// <summary>
    /// Returns what status and next-attempt delay an attempt with
    /// <paramref name="attempts"/> total attempts (including this one) produces.
    /// </summary>
    public static (string Status, TimeSpan? Delay) Classify(
        int attempts,
        int? statusCode,
        bool networkError)
    {
        if (networkError)
        {
            return attempts > MaxRetries
                ? ("dead_letter", null)
                : ("failed", Backoffs[Math.Min(attempts - 1, Backoffs.Length - 1)]);
        }

        var code = statusCode ?? 0;
        if (code is >= 200 and <= 299)
        {
            return ("succeeded", null);
        }

        if (IsRetryableStatus(code))
        {
            return attempts > MaxRetries
                ? ("dead_letter", null)
                : ("failed", Backoffs[Math.Min(attempts - 1, Backoffs.Length - 1)]);
        }

        // 3xx (no redirect follow), 4xx other than 408/425/429, and 1xx.
        return ("dead_letter", null);
    }
}
