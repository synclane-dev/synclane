using System.Globalization;
using System.Text.Json;

namespace SyncLane.Http;

/// <summary>
/// A page number or a record offset in a query parameter. The last page is the first one shorter than the page size,
/// or, without a size, the first empty one.
/// </summary>
/// <remarks>
/// A page number does not point at a record, so records that change while the job pages move the pages under it: one
/// that leaves the list moves every later record up by one, and the next page starts a record late. Between two pages
/// of one run little moves. Between an attempt that failed and the next one, a minute or more later, much can, and
/// the records skipped would never be read again. So a job whose attempt failed after saving a page starts again from
/// the first page, once: the cursor it pages on then carries <see cref="Restarted"/>, and a second failure goes on from
/// where it stopped, so that a page that always fails still uses up the job's attempts instead of being reached again
/// and again.
/// <para>A window that is read once would lose even the few records that move during one run: see
/// <see cref="BackwardPagination"/>, which reads the same pages in the other direction.</para>
/// </remarks>
internal sealed class NumberedPagination(
    string recipe, bool isOffset, string param, long start, int? size, string? sizeParam) : IPaginator
{
    /// <summary>Marks the cursors of a job that already started again once.</summary>
    private const char Restarted = 'r';

    /// <summary>What the cursor holds, as messages name it.</summary>
    public string Kind => isOffset ? "offset" : "page";

    public string? Resume(string? cursor, bool failedBefore) =>
        failedBefore && cursor is not null && !cursor.EndsWith(Restarted) ? Restarted.ToString() : cursor;

    public SyncResult<PageRequest> Request(string? cursor, int maxPages)
    {
        if (!TryRead(cursor, out var current, out _))
            return SyncResult<PageRequest>.Failure(HttpErrors.CursorUnreadable(recipe, Kind));

        var pagesRead = isOffset ? (current - start) / size!.Value : current - start;
        if (pagesRead >= maxPages)
            return SyncResult<PageRequest>.Failure(HttpErrors.TooManyPages(recipe, maxPages));

        return SyncResult<PageRequest>.Success(At(current));
    }

    /// <summary>The request for a page by its place, the first being 1 whatever the API starts counting from.</summary>
    public PageRequest Page(long place) => At(start + (place - 1) * (isOffset ? size!.Value : 1));

    /// <summary>Whether another page may follow one with these records.</summary>
    public bool IsFull(JsonElement records) => records.GetArrayLength() is var count && size is { } full ? count >= full : count > 0;

    public SyncResult<string?> Next(string? cursor, PageAnswer answer)
    {
        if (!IsFull(answer.Records) || !TryRead(cursor, out var current, out var restarted))
            return SyncResult<string?>.Success(null);

        var next = (isOffset ? current + answer.Records.GetArrayLength() : current + 1).ToString(CultureInfo.InvariantCulture);
        return SyncResult<string?>.Success(restarted ? next + Restarted : next);
    }

    private PageRequest At(long value)
    {
        List<KeyValuePair<string, string>> query = [new(param, value.ToString(CultureInfo.InvariantCulture))];
        if (sizeParam is not null)
            query.Add(new(sizeParam, size!.Value.ToString(CultureInfo.InvariantCulture)));

        return new PageRequest(query, null);
    }

    private bool TryRead(string? cursor, out long current, out bool restarted)
    {
        restarted = cursor is not null && cursor.EndsWith(Restarted);
        var number = restarted ? cursor![..^1] : cursor;
        if (string.IsNullOrEmpty(number))
        {
            current = start;
            return true;
        }

        return long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out current) && current >= start;
    }
}
