using System.Globalization;
using System.Net.Http.Json;

namespace Citus.Business.Blazor.Services;

/// <summary>
/// P1.5: one server-paged list response — the rows for the requested page plus
/// the total count read from the endpoint's <c>X-Total-Count</c> header. Falls
/// back to the page row count when the header is absent (older proxies).
/// </summary>
public sealed record PagedList<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize)
{
    public int PageCount => PageSize <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling(Total / (double)PageSize));

    public bool HasPrevious => Page > 1;

    public bool HasNext => Page < PageCount;

    public static PagedList<T> Empty(int page, int pageSize) =>
        new(Array.Empty<T>(), 0, page, pageSize);

    public static PagedList<T> FromResponse(IReadOnlyList<T> items, HttpResponseMessage response, int page, int pageSize)
    {
        var total = items.Count;
        if (response.Headers.TryGetValues("X-Total-Count", out var values))
        {
            var raw = values.FirstOrDefault();
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
            {
                total = parsed;
            }
        }

        return new PagedList<T>(items, total, page, pageSize);
    }

    public static async Task<PagedList<T>> ReadAsync(
        HttpResponseMessage response,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var items = await response.Content.ReadFromJsonAsync<T[]>(cancellationToken) ?? Array.Empty<T>();
        return FromResponse(items, response, page, pageSize);
    }
}
