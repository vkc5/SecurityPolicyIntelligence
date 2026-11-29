using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;
using SecurityPolicy.Contracts.Common;

namespace SecurityPolicy.Web.ViewModels;

public sealed record PagerModel(int Page, int PageSize, int TotalCount, int TotalPages, Func<int, string> UrlFor);

public sealed record EmptyStateModel(string Icon, string Title, string? Message = null, string? ActionText = null,
    string? ActionUrl = null, bool IsError = false);

public sealed record SortHeaderModel(string Text, string Url, bool IsActive, bool Descending);

public static class QueryUrls
{
    /// <summary>The current path and query with some parameters replaced (null removes a parameter).</summary>
    public static string With(this HttpRequest request, params (string Key, string? Value)[] changes)
    {
        var query = QueryHelpers.ParseQuery(request.QueryString.Value)
            .ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in changes)
        {
            if (string.IsNullOrEmpty(value))
            {
                query.Remove(key);
            }
            else
            {
                query[key] = value;
            }
        }

        return QueryHelpers.AddQueryString(request.Path.Value ?? "/", query.Where(p => !string.IsNullOrEmpty(p.Value)));
    }

    public static PagerModel Pager<T>(this HttpRequest request, PagedResponse<T> page) =>
        new(page.Page, page.PageSize, page.TotalCount, page.TotalPages,
            p => request.With(("page", Math.Clamp(p, 1, Math.Max(1, page.TotalPages)).ToString(CultureInfo.InvariantCulture))));

    public static SortHeaderModel Sort(this HttpRequest request, string text, string key, string? currentSort, string? currentDirection)
    {
        bool active = string.Equals(currentSort, key, StringComparison.OrdinalIgnoreCase);
        bool descending = active && string.Equals(currentDirection, "desc", StringComparison.OrdinalIgnoreCase);
        return new SortHeaderModel(text, request.With(("sort", key), ("direction", active && !descending ? "desc" : "asc"), ("page", null)),
            active, descending);
    }

    public static IReadOnlyList<(string Text, string? Url)> Crumbs(params (string Text, string? Url)[] items) => items;
}
