using Citus.Platform.Core.ApiKeys;

namespace Citus.Accounting.Api.Authorization;

/// <summary>
/// Endpoint metadata declaring which API key scope guards an <c>/api/v1</c>
/// endpoint. <see cref="AnyScope"/> means any valid, non-revoked, non-expired
/// key is accepted (used by <c>/api/v1/me</c>). The OpenAPI document is
/// generated from this metadata; the authentication filter enforces it.
/// </summary>
public sealed record ApiKeyScopeMetadata(string RequiredScope)
{
    public const string AnyScope = "*";

    public bool RequiresAnyValidKey => string.Equals(RequiredScope, AnyScope, StringComparison.Ordinal);

    public static ApiKeyScopeMetadata AnyValidKey { get; } = new(AnyScope);
}

/// <summary>Request-scoped holder for the authenticated API key principal.</summary>
public sealed class ApiKeyContextAccessor
{
    public ApiKeyPrincipal? Current { get; private set; }

    public void Set(ApiKeyPrincipal principal)
    {
        Current = principal ?? throw new ArgumentNullException(nameof(principal));
    }
}

/// <summary>
/// Process-local throttle for <c>platform_api_keys.last_used_at</c>: at most
/// one write per key per 60 seconds, regardless of request rate.
/// </summary>
public sealed class ApiKeyUsageTracker
{
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(60);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTimeOffset> _lastTouched = new();

    public bool ShouldTouch(Guid keyId, DateTimeOffset now)
    {
        if (_lastTouched.TryGetValue(keyId, out var last) && now - last < MinimumInterval)
        {
            return false;
        }

        _lastTouched[keyId] = now;
        return true;
    }
}

internal static class ApiKeyRequestReader
{
    public const string AuthorizationHeader = "Authorization";
    public const string ApiKeyHeader = "X-Api-Key";

    /// <summary>
    /// Reads the presented key from <c>Authorization: Bearer &lt;token&gt;</c>
    /// (preferred) or <c>X-Api-Key</c>. Returns <c>null</c> when neither is
    /// present or the value is blank.
    /// </summary>
    public static string? TryReadToken(HttpRequest request)
    {
        var authorization = request.Headers[AuthorizationHeader].ToString();
        if (!string.IsNullOrWhiteSpace(authorization))
        {
            const string bearer = "Bearer ";
            var trimmed = authorization.Trim();
            if (trimmed.StartsWith(bearer, StringComparison.OrdinalIgnoreCase))
            {
                var value = trimmed[bearer.Length..].Trim();
                if (value.Length > 0)
                {
                    return value;
                }
            }
        }

        var header = request.Headers[ApiKeyHeader].ToString();
        return string.IsNullOrWhiteSpace(header) ? null : header.Trim();
    }
}
