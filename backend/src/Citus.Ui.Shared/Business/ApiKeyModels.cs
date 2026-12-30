namespace Citus.Ui.Shared.Business;

/// <summary>Lifecycle states of an API key as displayed by Settings &gt; API keys.</summary>
public static class ApiKeyStatuses
{
    public const string Active = "active";
    public const string Expired = "expired";
    public const string Revoked = "revoked";

    public static string Resolve(ApiKeySummary key, DateTimeOffset now)
    {
        if (key.RevokedAt is not null)
        {
            return Revoked;
        }

        if (key.ExpiresAt is not null && key.ExpiresAt.Value <= now)
        {
            return Expired;
        }

        return Active;
    }

    public static string DisplayLabel(string? status) => status switch
    {
        Active => "Active",
        Expired => "Expired",
        Revoked => "Revoked",
        _ => string.IsNullOrWhiteSpace(status) ? "Unknown" : status,
    };
}

/// <summary>One selectable scope on the create form.</summary>
public sealed record ApiKeyScopeOption(string Value, string Description);

/// <summary>
/// Known scopes for the <c>/api/v1</c> surface. Mirrors the server-side
/// whitelist; the server remains authoritative and rejects unknown values.
/// </summary>
public static class ApiKeyScopeCatalog
{
    public static readonly IReadOnlyList<ApiKeyScopeOption> All =
    [
        new("customers:read", "Read customers and their custom fields"),
        new("customers:write", "Create customers"),
        new("jobs:read", "Read background jobs and their events"),
        new("jobs:write", "Cancel background jobs"),
        new("custom_fields:read", "Read customer custom fields"),
        new("custom_fields:write", "Write customer custom fields"),
    ];

    public static string DisplayLabel(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return "—";
        }

        var match = All.FirstOrDefault(option => string.Equals(option.Value, scope, StringComparison.Ordinal));
        return match is null ? scope : match.Value;
    }
}

/// <summary>Wire summary of one API key (<c>/accounting/platform/api-keys</c>).</summary>
public sealed record class ApiKeySummary
{
    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    public string KeyPrefix { get; init; } = string.Empty;

    public IReadOnlyList<string> Scopes { get; init; } = Array.Empty<string>();

    public string? CreatedByUserId { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? LastUsedAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public DateTimeOffset? RevokedAt { get; init; }

    public string? RevokedByUserId { get; init; }

    /// <summary>
    /// Plaintext token. Populated only by the create response; list and
    /// revoke responses never include it and the server stores only a hash.
    /// </summary>
    public string? Token { get; init; }
}
