using System.Globalization;

namespace SyncLane.Http;

/// <summary>
/// Whether a cursor points at a place in the list, such as page 3, rather than at a record. The list moves under such a
/// cursor, so one reading of it can miss any record. An API may hand out page numbers as links or as cursors, and then
/// only the name and the value of the parameter show it.
/// </summary>
internal static class PagePlaces
{
    private const int Highest = 100_000_000;

    private static readonly string[] Names = ["page", "offset", "skip", "start", "startat", "startindex", "p"];
    private static readonly string[] Sizes = ["size", "per", "limit", "count"];

    public static bool Has(HttpRecipe recipe, string? cursor) => recipe.Pagination switch
    {
        null => false,
        { Type: PaginationType.Page or PaginationType.Offset } => true,
        { Type: PaginationType.Cursor, Param: { } param } => cursor is not null
            && (PagingParam.IsInBody(param) ? IsPlace(param[(param.LastIndexOf('.') + 1)..], cursor.Trim('"')) : IsPlace(param, cursor)),
        { Type: PaginationType.NextUrl or PaginationType.LinkHeader } => Uri.TryCreate(cursor, UriKind.Absolute, out var url)
            && url.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
                .Any(pair => pair.Length == 2 && IsPlace(Uri.UnescapeDataString(pair[0]), pair[1])),
        _ => false
    };

    private static bool IsPlace(string name, string value)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number > Highest)
            return false;

        var letters = string.Concat(name.Where(char.IsAsciiLetter)).ToLowerInvariant();
        return Names.Contains(letters)
            || ((letters.Contains("page", StringComparison.Ordinal) || letters.Contains("offset", StringComparison.Ordinal))
                && !Sizes.Any(size => letters.Contains(size, StringComparison.Ordinal)));
    }
}
