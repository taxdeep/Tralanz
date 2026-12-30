namespace Citus.Platform.Core.ApiKeys;

/// <summary>
/// Result of inspecting a stored API key at request time. Callers map every
/// non-<see cref="Valid"/> outcome to the same 401 response so the API never
/// reveals whether a key is unknown, revoked, or expired.
/// </summary>
public enum ApiKeyValidation
{
    Valid,
    Missing,
    Unknown,
    Revoked,
    Expired,
}

public static class ApiKeyValidationPolicy
{
    public static ApiKeyValidation ValidateKey(PlatformApiKeyRecord? record, DateTimeOffset now)
    {
        if (record is null)
        {
            return ApiKeyValidation.Unknown;
        }

        if (record.RevokedAt is not null)
        {
            return ApiKeyValidation.Revoked;
        }

        if (record.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            return ApiKeyValidation.Expired;
        }

        return ApiKeyValidation.Valid;
    }

    public static bool IsValid(PlatformApiKeyRecord? record, DateTimeOffset now) =>
        ValidateKey(record, now) == ApiKeyValidation.Valid;
}

/// <summary>Stored API key metadata. The hash is never part of this model.</summary>
public sealed record PlatformApiKeyRecord(
    Guid Id,
    string CompanyId,
    string Name,
    string KeyPrefix,
    IReadOnlyList<string> Scopes,
    string? CreatedByUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    string? RevokedByUserId);

/// <summary>Key record joined with the owning company's current state.</summary>
public sealed record PlatformApiKeyAuthRecord(
    PlatformApiKeyRecord Key,
    string CompanyName,
    string CompanyCode,
    string CompanyStatus);

public sealed record PlatformApiKeyCreateRequest(
    string CompanyId,
    string Name,
    string KeyPrefix,
    string KeyHash,
    IReadOnlyList<string> Scopes,
    string? CreatedByUserId,
    DateTimeOffset? ExpiresAt);

public enum ApiKeyRevokeStatus
{
    Revoked,
    AlreadyRevoked,
    NotFound,
}

public sealed record ApiKeyRevokeOutcome(ApiKeyRevokeStatus Status, PlatformApiKeyRecord? Key);

/// <summary>Request-scoped identity of a key that passed authentication.</summary>
public sealed record ApiKeyPrincipal(
    Guid KeyId,
    string KeyPrefix,
    string KeyName,
    string CompanyId,
    string CompanyName,
    string CompanyCode,
    string CompanyStatus,
    IReadOnlyList<string> Scopes)
{
    public bool HasScope(string scope) =>
        Scopes.Contains(scope, StringComparer.Ordinal);
}
