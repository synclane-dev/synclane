using System.Globalization;
using System.Text.Json;

namespace SyncLane.Http;

/// <summary>
/// The next page is the recipe's own request with <c>{{window.start}}</c> moved to when the page's last record changed.
/// Nothing points at a place in the list, so records that move hide none: a change only moves a record to later pages.
/// The job stops at its window's end by itself, so an API that takes no end does not send it everything up to now.
/// </summary>
/// <remarks>
/// It rests on the list being sorted by that time, oldest first, so every page is checked for it. The start moves to just
/// before the last record's time rather than to it: an API may list what changed at that very moment or only after it, and
/// a page can end between two records of one moment. The last records come twice, which every sink allows for.
/// </remarks>
internal sealed class ChangeTimePagination(string recipe, string changedAt, RecordPath? hasMore, int? size, string? sizeParam, WindowFormat format) : IPaginator
{
    private const string CursorFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>The smallest step the recipe can write a time in.</summary>
    private readonly long _step = format == WindowFormat.UnixMilliseconds ? TimeSpan.TicksPerMillisecond : TimeSpan.TicksPerSecond;

    public SyncResult<PageRequest> Request(string? cursor, int maxPages)
    {
        DateTimeOffset? start = null;
        if (cursor is not null)
        {
            if (!TryRead(cursor, out var moved))
                return SyncResult<PageRequest>.Failure(HttpErrors.CursorUnreadable(recipe, "changeTime"));

            start = moved;
        }

        IReadOnlyList<KeyValuePair<string, string>> query = sizeParam is null ? [] : [new(sizeParam, size!.Value.ToString(CultureInfo.InvariantCulture))];
        return SyncResult<PageRequest>.Success(new PageRequest(query, null) { WindowStart = start });
    }

    public SyncResult<string?> Next(string? cursor, PageAnswer answer)
    {
        // Every page is checked, the only one of a small account too: a wrong order is then found on the first day.
        DateTimeOffset? last = null;
        foreach (var record in answer.Records.EnumerateArray())
        {
            if (record.ValueKind != JsonValueKind.Object || !record.TryGetProperty(changedAt, out var value) || !TryRead(value, out var changed))
                return SyncResult<string?>.Failure(HttpErrors.CursorValueInvalid(recipe, "fromLastRecord", Expected));

            if (changed < last)
                return SyncResult<string?>.Failure(HttpErrors.PageOutOfOrder(recipe, changedAt));

            last = changed;
        }

        var more = More(answer);
        if (!more.Succeeded)
            return SyncResult<string?>.Failure(more.Errors);

        // Records that changed exactly at the end are still read: an API that lists what changed after its start would not
        // list them in the window that begins there.
        if (!more.Value || last > answer.WindowEnd)
            return SyncResult<string?>.Success(null);

        var sent = cursor is not null && TryRead(cursor, out var moved) ? moved : answer.WindowStart;
        if (last is not { } end || new DateTimeOffset((end.UtcTicks - 1) / _step * _step, TimeSpan.Zero) is var next && next <= sent)
            return SyncResult<string?>.Failure(HttpErrors.PageNotAdvancing(recipe, changedAt));

        return SyncResult<string?>.Success(next.ToString(CursorFormat, CultureInfo.InvariantCulture));
    }

    private string Expected => format is WindowFormat.Unix or WindowFormat.UnixMilliseconds
        ? "a time as window.format says, or one with its time zone, as in 2026-10-01T00:00:00Z"
        : "a time with its time zone, as in 2026-10-01T00:00:00Z";

    /// <summary>Whether another page follows: what the API says, or else whether this one is full.</summary>
    private SyncResult<bool> More(PageAnswer answer)
    {
        if (hasMore is not null && hasMore.TryFind(answer.Root, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return SyncResult<bool>.Success(flag.ValueKind == JsonValueKind.True);

        // An API that leaves an empty list out of its answer leaves the flag out too.
        if (answer.Root.ValueKind == JsonValueKind.Object && !answer.Root.EnumerateObject().Any())
            return SyncResult<bool>.Success(false);

        return size is { } full
            ? SyncResult<bool>.Success(answer.Records.GetArrayLength() >= full)
            : SyncResult<bool>.Failure(HttpErrors.CursorValueInvalid(recipe, "hasMore", "true or false"));
    }

    private static bool TryRead(string cursor, out DateTimeOffset moment) =>
        DateTimeOffset.TryParseExact(cursor, CursorFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out moment);

    /// <summary>A time without a zone is refused: read as UTC while it is hours ahead, it would skip those hours in silence.</summary>
    private bool TryRead(JsonElement value, out DateTimeOffset moment)
    {
        moment = default;
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };

        if (format is WindowFormat.Unix or WindowFormat.UnixMilliseconds && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            var ticks = Math.Abs(number) < (decimal)long.MaxValue / _step ? decimal.Truncate(number * _step) + DateTimeOffset.UnixEpoch.Ticks : -1;
            if (ticks < _step || ticks > DateTimeOffset.MaxValue.Ticks)
                return false;

            moment = new DateTimeOffset((long)ticks, TimeSpan.Zero);
            return true;
        }

        return value.ValueKind == JsonValueKind.String
            && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var zoned) && zoned.Kind != DateTimeKind.Unspecified
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out moment)
            && moment.UtcTicks >= _step;
    }
}
