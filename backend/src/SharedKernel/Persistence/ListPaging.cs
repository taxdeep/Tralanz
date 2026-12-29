namespace SharedKernel.Persistence;

/// <summary>
/// P1.5: one server-paged slice of a list endpoint. <see cref="Total"/> is the
/// full count of rows matching the filter before <c>LIMIT</c>/<c>OFFSET</c>.
/// </summary>
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total);

/// <summary>
/// Normalized list-paging request. <see cref="Page"/> is 1-based,
/// <see cref="Offset"/> is <c>(Page - 1) * PageSize</c>, and <see cref="Query"/>
/// / <see cref="Sort"/> are trimmed (Sort is lower-cased for whitelist matching).
/// </summary>
public readonly record struct ListPageRequest(
    int Page,
    int PageSize,
    int Offset,
    int Limit,
    string? Query,
    string? Sort);

/// <summary>
/// Shared paging math for every list endpoint (P1.5). Callers pass the raw
/// optional query values; invalid or missing values fall back to page 1 /
/// <see cref="DefaultPageSize"/>, and the page size is capped at
/// <see cref="MaxPageSize"/>.
/// </summary>
public static class ListPaging
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    public static ListPageRequest Resolve(int? page, int? pageSize, string? query, string? sort)
    {
        var resolvedPage = page is > 0 ? page.Value : 1;
        var resolvedSize = pageSize is > 0 ? pageSize.Value : DefaultPageSize;
        if (resolvedSize > MaxPageSize) resolvedSize = MaxPageSize;

        return new ListPageRequest(
            resolvedPage,
            resolvedSize,
            (resolvedPage - 1) * resolvedSize,
            resolvedSize,
            string.IsNullOrWhiteSpace(query) ? null : query.Trim(),
            string.IsNullOrWhiteSpace(sort) ? null : sort.Trim().ToLowerInvariant());
    }

    /// <summary>
    /// Builds a SQL ILIKE pattern that treats %, _ and \ in the operator's
    /// search text as literals.
    /// </summary>
    public static string ContainsPattern(string query) =>
        "%" + query
            .Replace("\\", "\\\\")
            .Replace("%", "\\%")
            .Replace("_", "\\_") + "%";
}
