using System.Globalization;

namespace SyncLane.Http;

/// <summary>
/// Reads a closed window by page number or offset from its last page back to its first.
/// </summary>
/// <remarks>
/// Once a window has ended, a record that changes leaves it and none comes in, so records only move towards the first
/// page. Read forwards, a record moves onto a page that was already read and is skipped for good. Read backwards, it
/// moves onto a page still to be read, and at worst is read twice.
/// <para>
/// The last page is found first: pages 1, 2, 4, 8 and so on until one is not full, then halving between the last full
/// page and that one. Each of these pages is written like any other, so what is below the last full page is already
/// stored when reading back starts. Paging back ends with page 1, which is read again, because records have moved onto
/// it since the first request.
/// </para>
/// <para>
/// Some APIs refuse a page past the end instead of answering with an empty one, and some refuse a page past a depth
/// they allow. Both look the same, so a refusal only narrows the search. When the first page after the last full one is
/// known by a refusal alone, it is asked for once more and the refusal then counts, as it does when reading forwards:
/// the job is abandoned rather than completed without the records behind it.
/// </para>
/// </remarks>
internal sealed class BackwardPagination(string recipe, NumberedPagination pages) : IPaginator
{
    private const string Finding = "find:";
    private const string Reading = "down:";

    /// <summary>Whether <paramref name="cursor"/> was written by this paging, whatever the recipe says now.</summary>
    public static bool Wrote(string? cursor) =>
        cursor is not null && (cursor.StartsWith(Finding, StringComparison.Ordinal) || cursor.StartsWith(Reading, StringComparison.Ordinal));

    public SyncResult<PageRequest> Request(string? cursor, int maxPages)
    {
        if (cursor is null)
            return SyncResult<PageRequest>.Success(pages.Page(1));

        if (TryReadDown(cursor, out var page))
            return SyncResult<PageRequest>.Success(pages.Page(page));

        if (!Search.TryParse(cursor, out var search))
            return SyncResult<PageRequest>.Failure(HttpErrors.CursorUnreadable(recipe, pages.Kind));

        // A full page at the limit has another behind it, or the API ignores the page parameter.
        return search.Full >= maxPages
            ? SyncResult<PageRequest>.Failure(HttpErrors.TooManyPages(recipe, maxPages))
            : SyncResult<PageRequest>.Success(pages.Page(Math.Min(search.Probe, maxPages)) with { MayBePastEnd = !search.IsLastWord });
    }

    public SyncResult<string?> Next(string? cursor, PageAnswer answer) => SyncResult<string?>.Success(After(cursor, pages.IsFull(answer.Records)));

    public string? NextAfterRefusal(string? cursor) =>
        Search.TryParse(cursor, out var search) ? (search with { Short = search.Probe, Refused = true }).ToString() : null;

    private static string? After(string? cursor, bool full)
    {
        if (cursor is null)
            return full ? new Search(1, null, false).ToString() : null;

        if (TryReadDown(cursor, out var page))
            return page > 1 ? Down(page - 1) : null;

        if (!Search.TryParse(cursor, out var search))
            return null;

        var probe = search.Probe;
        search = full
            ? search with { Full = probe, Short = search.Short > probe ? search.Short : null, Refused = search.Refused && search.Short > probe }
            : search with { Short = probe, Refused = false };

        if (search.Short != search.Full + 1 || search.Refused)
            return search.ToString();

        // The last full page was read just now, after the short one behind it, so reading back goes on from the page before.
        return Down(full ? search.Full - 1 : search.Full);
    }

    private static string Down(long page) => string.Create(CultureInfo.InvariantCulture, $"{Reading}{page}");

    private static bool TryReadDown(string cursor, out long page)
    {
        page = 0;
        return cursor.StartsWith(Reading, StringComparison.Ordinal) && TryReadPage(cursor.AsSpan(Reading.Length), out page);
    }

    private static bool TryReadPage(ReadOnlySpan<char> text, out long page) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out page) && page >= 1;

    /// <summary>
    /// Where the search for the last page stands: the last page known to be full, the first known not to be, and whether
    /// that is known only because the API refused it. Written as <c>find:8:16</c>, <c>find:8:</c> or <c>find:8:16x</c>.
    /// </summary>
    private readonly record struct Search(long Full, long? Short, bool Refused)
    {
        private const char RefusedMark = 'x';

        /// <summary>The page to ask for next: twice as far, halfway, or the refused page itself once nothing is between.</summary>
        public long Probe => Short is not { } end ? Full * 2 : IsLastWord ? end : Full + (end - Full) / 2;

        /// <summary>Whether the next answer decides, so that a refusal is one.</summary>
        public bool IsLastWord => Short == Full + 1;

        public static bool TryParse(string? cursor, out Search search)
        {
            search = default;
            if (cursor is null || !cursor.StartsWith(Finding, StringComparison.Ordinal))
                return false;

            var text = cursor.AsSpan(Finding.Length);
            var refused = text.EndsWith([RefusedMark]);
            if (refused)
                text = text[..^1];

            var colon = text.IndexOf(':');
            if (colon < 0 || !TryReadPage(text[..colon], out var full) || full > int.MaxValue)
                return false;

            var after = text[(colon + 1)..];
            if (after.IsEmpty)
            {
                search = new Search(full, null, false);
                return !refused;
            }

            if (!TryReadPage(after, out var end) || end <= full)
                return false;

            search = new Search(full, end, refused);
            return true;
        }

        public override string ToString() =>
            string.Create(CultureInfo.InvariantCulture, $"{Finding}{Full}:{Short}{(Refused ? RefusedMark.ToString() : "")}");
    }
}
