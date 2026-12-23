using System.Globalization;

namespace SyncLane.Planning;

/// <summary>
/// Reads all of an owner's history again, oldest first, for a windowed type with <c>verify</c>: the daily look reaches
/// back to where the last one ended, and a record that history missed lies further back.
/// </summary>
/// <remarks>
/// It goes a job at a time and rests after each, so it needs no guess of how large an account is: one of a thousand
/// records is through within a day, and one of a million takes long and costs its rate limit no more for it.
/// </remarks>
internal static class HistoryScan
{
    /// <summary>What the jobs of a scan start their key with, before the moment it began.</summary>
    public const string KeyPrefix = $"{SecondLook.KeyPrefix}history/";

    /// <summary>
    /// For each page it reads, a scan lets this many periods of the type pass. A period is at least one request, so scans
    /// add at most a fifth to the requests of an owner's regular windows.
    /// </summary>
    public const int PeriodsPerPage = 5;

    /// <summary>
    /// How much longer than the last job the next one may be. Jobs aim at <see cref="SecondLook.FewRecords"/> records: a
    /// day a job would cost a small account a request for each day of its history, most of them empty.
    /// </summary>
    public const int MostGrowth = 4;

    /// <summary>A scan begins no sooner than this after the one before it, however small the account is.</summary>
    public static readonly TimeSpan MostOften = TimeSpan.FromDays(7);

    /// <summary>Whether the owner's scan has something to do now.</summary>
    public static bool IsDue(JobType type, TypeCoverage seen, DateTimeOffset now)
    {
        // Not when the handler cannot tell what the destination lacks: a recipe that does not send the end of a window is
        // such a one, and each of its jobs would read everything from its start to now. The first daily look shows it,
        // unless it was empty, as every look at a silent account is.
        if (type.Rule is not WindowedRule { Verify: true, Every: { } every } || seen.Look is not { Day: not null, Counts: not false } look)
            return false;

        if (look.Scan is not { } scan)
            return CanBegin(seen);

        var rested = scan.At + every * PeriodsPerPage * scan.Pages;
        return scan.ReadTo < scan.To
            ? !scan.Outstanding && now >= rested
            : now >= rested && now >= scan.At + MostOften && CanBegin(seen);
    }

    /// <summary>
    /// What a scan that is due does: its next job, or, without one under way, its beginning. The job follows in the next
    /// round. Neither when there is nothing to read.
    /// </summary>
    /// <param name="owner">The owner.</param>
    /// <param name="type">The job type.</param>
    /// <param name="seen">What exists for them.</param>
    /// <param name="loaded">The windows <see cref="ISyncLane.MarkLoadedAsync"/> marked, oldest first. The records in them are kept elsewhere, so they are not read.</param>
    /// <param name="now">The time of the round.</param>
    public static (PlannedJob? Job, ScanStart? Start) Plan(
        JobOwner owner, JobType type, TypeCoverage seen, IReadOnlyList<JobWindow> loaded, DateTimeOffset now)
    {
        var rule = (WindowedRule)type.Rule!;
        var scan = seen.Look!.Scan;
        if (scan is not null && scan.ReadTo < scan.To && Next(scan, rule, loaded) is { } window)
        {
            return (new PlannedJob(
                owner.Key, owner.LaneOrKey, type.Name, JobMode.Manual, Priorities.Last(type.Priority), window.Start, window.End,
                $"{KeyPrefix}{scan.At.ToUnixTimeMilliseconds()}/{DedupKeys.Format(window.Start)}/{DedupKeys.Format(window.End)}", RequestedBy: SecondLook.RequestedBy), null);
        }

        if (!CanBegin(seen))
            return default;

        // Up to where the regular windows are through, so that nothing it reads is still on its way.
        var from = After(seen.InitialFrom!.Value, loaded);
        var to = Slots.WholeSeconds(seen.CompletedTo!.Value - rule.Overlap);
        if (seen.OpenRecurringFrom < to)
            to = seen.OpenRecurringFrom.Value;
        foreach (var range in loaded.Reverse())
        {
            if (range.Start < to && to <= range.End)
                to = range.Start;
        }

        return to > from
            ? (null, new ScanStart(owner.Key, type.Name, scan?.At, DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds()), from, to))
            : default;
    }

    public static bool IsKey(string key) => key.StartsWith(KeyPrefix, StringComparison.Ordinal);

    /// <summary>When the scan a job belongs to began. With the owner and type it names the scan.</summary>
    public static DateTimeOffset BeganAt(string key) => SecondLook.MomentAfter(KeyPrefix, key);

    // History that is still loading is not missing.
    private static bool CanBegin(TypeCoverage seen) =>
        seen is { InitialFrom: not null, CompletedTo: not null, OpenHistoryTo: null };

    private static JobWindow? Next(ScanState scan, WindowedRule rule, IReadOnlyList<JobWindow> loaded)
    {
        var start = After(scan.ReadTo, loaded);

        // A job that was given up may have been too long.
        var length = scan.GivenUp || scan.Step is not { } step || step < rule.Slice ? rule.Slice : step;
        var end = scan.To - start > length ? start + length : scan.To;
        foreach (var range in loaded)
        {
            if (range.Start > start && range.Start < end)
                end = range.Start;
        }

        return end > start ? new JobWindow(start, Whole(end, scan.To)) : null;
    }

    // A step is a product and has fractions of a second, which few APIs take.
    private static DateTimeOffset Whole(DateTimeOffset end, DateTimeOffset last) => end == last ? end : Slots.WholeSeconds(end);

    private static DateTimeOffset After(DateTimeOffset start, IReadOnlyList<JobWindow> loaded)
    {
        foreach (var range in loaded)
        {
            if (range.Start <= start && start < range.End)
                start = range.End;
        }

        return start;
    }
}

/// <summary>Where the latest scan of one owner and type stands.</summary>
/// <param name="At">When it began, in whole milliseconds: it names the scan in the keys of its jobs.</param>
/// <param name="To">Where it ends.</param>
/// <param name="ReadTo">How far it has read.</param>
/// <param name="Step">How long the next job may be, going by how many records the last one read. <c>null</c> before the first.</param>
/// <param name="Pages">The pages it has read.</param>
/// <param name="Outstanding">A job of a scan has not reached an end yet.</param>
/// <param name="GivenUp">A job of a scan was given up, and is still kept.</param>
internal sealed record ScanState(DateTimeOffset At, DateTimeOffset To, DateTimeOffset ReadTo, TimeSpan? Step, long Pages, bool Outstanding, bool GivenUp);

/// <summary>A scan that begins. <paramref name="Before"/> is the one it follows, so that of two planners only one begins it.</summary>
internal sealed record ScanStart(string Owner, string Type, DateTimeOffset? Before, DateTimeOffset At, DateTimeOffset From, DateTimeOffset To);
