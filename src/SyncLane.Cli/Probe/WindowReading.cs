namespace SyncLane.Cli.Probe;

/// <summary>
/// Reads from two answers whether the API kept to a narrower window, and by which of a record's dates. The first answer
/// shows which records there are on both sides of the new bound; without one on the far side, an answer proves nothing.
/// </summary>
internal static class WindowReading
{
    /// <summary>Whether a field stayed inside a bound, or <c>null</c> when no record could have shown that it did not.</summary>
    /// <param name="before">The field on the first page of the whole window.</param>
    /// <param name="narrowed">The first page of the narrower window.</param>
    /// <param name="outside">Whether a value lies beyond the bound, given how loosely the field tells the time.</param>
    private static bool? Kept(DateField before, PageSeen narrowed, Func<DateTimeOffset, TimeSpan, bool> outside)
    {
        if (!before.Values.Any(value => outside(value, before.Slack)))
            return null;

        if (narrowed.Count == 0)
            return before.Values.All(value => outside(value, before.Slack));

        return narrowed.Dates.FirstOrDefault(field => field.Path == before.Path) is { } after
            ? !after.Values.Any(value => outside(value, after.Slack))
            : null;
    }

    public static bool? KeptStart(DateField before, PageSeen narrowed, DateTimeOffset start) =>
        Kept(before, narrowed, (value, slack) => value < start - slack);

    public static bool? KeptEnd(DateField before, PageSeen narrowed, DateTimeOffset end) =>
        Kept(before, narrowed, (value, slack) => value > end + slack);

    /// <summary>Which date the start of the window is compared with, going by an answer to a later start.</summary>
    public static Followed Start(PageSeen first, PageSeen narrowed, DateTimeOffset start)
    {
        var read = first.Dates.Select(field => (Field: field, Kept: KeptStart(field, narrowed, start))).ToList();
        var change = read.FirstOrDefault(found => found is { Field.IsChange: true, Kept: true }).Field;
        var others = read.Where(found => !found.Field.IsChange && found.Kept == true).Select(found => found.Field).ToList();

        if (change is null)
        {
            if ((others.FirstOrDefault(field => field.IsCreation) ?? others.FirstOrDefault()) is { } other)
                return new Followed(other, Missed: read.FirstOrDefault(found => found is { Field.IsChange: true, Kept: false }).Field);

            return new Followed(null, Ignored: read.Any(found => found.Kept == false));
        }

        // A list by change time holds every record of the first page that changed after the new start, on its first page
        // too, since it is the same list with records left out. Those created before the start tell the two apart.
        foreach (var creation in others.Where(field => field.IsCreation))
        {
            return change.Values.Zip(creation.Values).Any(pair => pair.First >= start + change.Slack && pair.Second < start - creation.Slack)
                ? new Followed(creation, Missed: change)
                : new Followed(change, Unsure: creation);
        }

        return new Followed(change, Unsure: read.FirstOrDefault(found => found is { Field.IsCreation: true, Kept: null }).Field);
    }

    /// <summary>A moment with records of the page on both sides of it by this field, or <c>null</c> when they are too close together.</summary>
    public static DateTimeOffset? Middle(DateField field)
    {
        var moments = field.Values.Distinct().Order().ToList();
        var middle = Second(moments[moments.Count / 2]);
        return moments[0] < middle - field.Slack && moments[^1] >= middle ? middle : null;
    }

    /// <summary>A moment inside a day, with a record earlier on the same day, or <c>null</c> when the page has no such day.</summary>
    public static DateTimeOffset? MiddleOfDay(DateField field)
    {
        if (!field.IsExact)
            return null;

        foreach (var day in field.Values.GroupBy(value => value.UtcDateTime.Date))
        {
            var last = Second(day.Max());
            if (day.Min() < last - field.Slack)
                return last;
        }

        return null;
    }

    private static DateTimeOffset Second(DateTimeOffset moment) => DateTimeOffset.FromUnixTimeSeconds(moment.ToUnixTimeSeconds());
}

/// <summary>The date of a record the API compares a window with, as two answers show it.</summary>
/// <param name="Field">The field, or <c>null</c> when none was seen to be followed.</param>
/// <param name="Missed">The date of a record's last change, when the API does not go by it: later changes never come.</param>
/// <param name="Unsure">The date of creation, when nothing on the page tells whether the API goes by it instead.</param>
/// <param name="Ignored">Whether records from before the start came all the same.</param>
internal sealed record Followed(DateField? Field, DateField? Missed = null, DateField? Unsure = null, bool Ignored = false);
