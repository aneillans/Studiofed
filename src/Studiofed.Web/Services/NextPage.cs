using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;

namespace Studiofed.Web.Services;

/// <summary>
/// Where a list continues, sent as a <c>Link: &lt;...&gt;; rel="next"</c> header, as Mastodon does. The last item shown
/// doesn't always say: a boosted post has the time it was posted, and a page is shorter when a post was in it twice.
/// The last page has no header.
/// </summary>
public static class NextPage
{
    /// <summary>
    /// One page, newest first, of several lists that are each newest first and were asked for <paramref name="limit"/> + 1
    /// items, so that a longer one shows. An item in them twice shows once, at its newest place. <c>Next</c> is the time
    /// the next page comes before, or null when there is none.
    /// </summary>
    public static (List<T> Items, DateTimeOffset? Next) Of<T>(int limit, Func<T, Guid> key, Func<T, DateTimeOffset> at, params IReadOnlyList<T>[] lists)
    {
        var merged = lists.SelectMany(x => x).GroupBy(key).Select(g => g.MaxBy(at)!).OrderByDescending(at).ToList();
        var items = merged.Take(limit).ToList();

        // Nothing older than the end of a list that goes on can be counted on, as more of that list belongs there.
        var ends = lists.Where(x => x.Count > limit).Select(x => at(x[^1])).ToList();
        if (merged.Count > limit)
        {
            ends.Add(at(items[^1]));
        }

        return (items, ends.Count > 0 ? ends.Max() : null);
    }

    public static void SetLink(HttpRequest request, DateTimeOffset? before)
        => SetLink(request, "before", before?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));

    /// <summary>Links to this same list with <paramref name="cursor"/> set to <paramref name="value"/>, unless it's null.</summary>
    public static void SetLink(HttpRequest request, string cursor, string? value)
    {
        if (value is null)
        {
            return;
        }

        var query = request.Query.Where(x => !string.Equals(x.Key, cursor, StringComparison.OrdinalIgnoreCase))
            .SelectMany(x => x.Value.Select(v => KeyValuePair.Create(x.Key, v)))
            .Append(KeyValuePair.Create(cursor, (string?)value));
        var address = QueryHelpers.AddQueryString(request.PathBase.Add(request.Path).ToUriComponent(), query);
        request.HttpContext.Response.Headers.Link = $"<{address}>; rel=\"next\"";
    }
}
