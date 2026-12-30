using System.Security.Cryptography;
using System.Text;

namespace Citus.Platform.Core.Webhooks;

/// <summary>
/// Signature scheme: <c>X-Tralanz-Signature: t=&lt;unix-seconds&gt;,v1=&lt;hex&gt;</c>
/// where <c>v1 = hex(HMAC-SHA256(secret, utf8(t + "." + rawBody)))</c>.
/// No secret rotation in P2; comparison is constant-time.
/// </summary>
public static class WebhookSignature
{
    public const string HeaderName = "X-Tralanz-Signature";

    public static string ComputeV1(string secret, long timestampSeconds, string rawBody)
    {
        if (string.IsNullOrEmpty(secret))
        {
            throw new ArgumentException("Webhook secret is required.", nameof(secret));
        }

        return ComputeSignatureOverMessage(secret, $"{timestampSeconds}.{rawBody}");
    }

    /// <summary>Raw HMAC-SHA256 hex over an explicit message (used for known-answer vectors).</summary>
    public static string ComputeSignatureOverMessage(string secret, string message) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(message)))
            .ToLowerInvariant();

    public static string BuildHeader(string secret, long timestampSeconds, string rawBody) =>
        $"t={timestampSeconds},v1={ComputeV1(secret, timestampSeconds, rawBody)}";

    public static bool VerifyHeader(
        string secret,
        long timestampSeconds,
        string rawBody,
        string providedSignatureHeader)
    {
        if (string.IsNullOrWhiteSpace(providedSignatureHeader))
        {
            return false;
        }

        var parts = providedSignatureHeader.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string? providedV1 = null;
        foreach (var part in parts)
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0] == "v1")
            {
                providedV1 = kv[1];
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(providedV1))
        {
            return false;
        }

        var expected = ComputeV1(secret, timestampSeconds, rawBody);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(providedV1.Trim().ToLowerInvariant()));
    }
}
