using Microsoft.EntityFrameworkCore;

namespace Waypoint.Application.Common;

/// <summary>1-based page request with a hard upper bound, so no caller can ask for "everything".</summary>
public sealed record PageRequest(int Page = 1, int PageSize = 25)
{
    public const int MaxPageSize = 100;

    public int SafePage => Math.Max(1, Page);

    public int SafePageSize => Math.Clamp(PageSize, 1, MaxPageSize);

    public int Skip => (SafePage - 1) * SafePageSize;
}

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount)
{
    public int TotalPages => Math.Max(1, (int)Math.Ceiling(TotalCount / (double)PageSize));

    public bool HasNext => Page < TotalPages;

    public bool HasPrevious => Page > 1;
}

public static class PagingExtensions
{
    /// <summary>Counts, then fetches one page. The query MUST already be ordered (with a unique tiebreaker such as Id).</summary>
    public static async Task<PagedResult<T>> ToPagedAsync<T>(this IQueryable<T> orderedQuery, PageRequest page, CancellationToken ct)
    {
        var total = await orderedQuery.CountAsync(ct);
        var items = await orderedQuery.Skip(page.Skip).Take(page.SafePageSize).ToListAsync(ct);
        return new PagedResult<T>(items, page.SafePage, page.SafePageSize, total);
    }
}
