using System.Globalization;

namespace SyncLane.Cli.Probe;

/// <summary>
/// Whether the address of the next page holds a page number, and nothing that points at a record. Such an address skips
/// records that move while the pages are read, and only paging by <c>page</c> can read them from the last to the first.
/// </summary>
internal static class NextLink
{
    private static readonly string[] PageParams = ["page", "page_number", "pagenumber", "pageno"];
    private static readonly string[] CursorHints = ["cursor", "token", "after", "before", "continuation", "marker", "scroll"];

    /// <summary>The address a <c>Link</c> header marks as next, or <c>null</c>.</summary>
    public static string? Target(string header)
    {
        var mark = header.IndexOf("rel=\"next\"", StringComparison.OrdinalIgnoreCase);
        var open = mark < 0 ? -1 : header.LastIndexOf('<', mark);
        var close = open < 0 ? -1 : header.IndexOf('>', open);
        return close < 0 ? null : header[(open + 1)..close];
    }

    /// <summary>The parameter that holds the page number and the number, or <c>null</c>.</summary>
    public static (string Param, int Page)? Numbered(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url))
            return null;

        var pairs = url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair => pair.Split('=', 2))
            .Where(pair => pair.Length == 2).Select(pair => (Name: Uri.UnescapeDataString(pair[0]), Value: pair[1])).ToList();

        // updated_after is a filter with a date; after and page_after hold a place no one can compute.
        if (pairs.Any(pair => CursorHints.Any(hint => pair.Name.Equals(hint, StringComparison.OrdinalIgnoreCase)
            || pair.Name.EndsWith("_cursor", StringComparison.OrdinalIgnoreCase)
            || pair.Name.Contains("page", StringComparison.OrdinalIgnoreCase) && pair.Name.Contains(hint, StringComparison.OrdinalIgnoreCase))))
            return null;

        foreach (var (name, value) in pairs)
        {
            if (PageParams.Contains(name, StringComparer.OrdinalIgnoreCase) && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var page))
                return (name, page);
        }

        return null;
    }
}
