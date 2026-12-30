namespace Citus.Platform.Core.ApiKeys;

/// <summary>
/// Scope whitelist for the P2 <c>/api/v1</c> surface. A scope has the shape
/// <c>&lt;resource&gt;:&lt;read|write&gt;</c>; <c>write</c> never implies
/// <c>read</c>, so callers that need both must be granted both.
/// </summary>
public static class ApiKeyScopes
{
    public const string CustomersRead = "customers:read";
    public const string CustomersWrite = "customers:write";
    public const string JobsRead = "jobs:read";
    public const string JobsWrite = "jobs:write";
    public const string CustomFieldsRead = "custom_fields:read";
    public const string CustomFieldsWrite = "custom_fields:write";

    public static readonly IReadOnlyList<string> All =
    [
        CustomersRead,
        CustomersWrite,
        JobsRead,
        JobsWrite,
        CustomFieldsRead,
        CustomFieldsWrite,
    ];

    private static readonly IReadOnlySet<string> Known =
        All.ToHashSet(StringComparer.Ordinal);

    public static bool IsKnown(string? scope) =>
        !string.IsNullOrWhiteSpace(scope) && Known.Contains(scope.Trim().ToLowerInvariant());

    /// <summary>
    /// Trims and lowercases the supplied scopes, rejects unknown tokens, and
    /// returns a sorted de-duplicated list. Empty / null input is allowed (a
    /// key with no scopes can still call <c>/api/v1/me</c>).
    /// </summary>
    public static bool TryNormalize(
        IEnumerable<string>? scopes,
        out string[] normalized,
        out string? error)
    {
        normalized = Array.Empty<string>();
        error = null;
        if (scopes is null)
        {
            return true;
        }

        var values = new List<string>();
        foreach (var raw in scopes)
        {
            var value = (raw ?? string.Empty).Trim().ToLowerInvariant();
            if (value.Length == 0)
            {
                error = "Scope values must not be blank.";
                return false;
            }

            if (!Known.Contains(value))
            {
                error = $"Unknown API key scope '{value}'. Allowed: {string.Join(", ", All)}.";
                return false;
            }

            values.Add(value);
        }

        normalized = values
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToArray();
        return true;
    }
}
