using System.Globalization;

namespace SyncLane.Planning;

/// <summary>
/// The second look a windowed type with <c>verify</c> takes at finished days: once a day, what changed since the last
/// look that saw anything is read again and stored, so what the first reading missed is found.
/// </summary>
/// <remarks>
/// A look goes on from the last one that saw a record, not from yesterday: an API that answers with an empty list for
/// two days answers the look with one too, and that look has confirmed nothing. In a simulation of a list that was empty
/// for 60 hours, looks at yesterday alone left 3,914 of 6,172 records wrong, and looks that go on from there none.
/// </remarks>
internal static class SecondLook
{
    /// <summary>What every job of a look starts its key with.</summary>
    public const string KeyPrefix = "synclane-verify:";

    /// <summary>Who the jobs of a look say asked for them.</summary>
    public const string RequestedBy = "verify";

    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>How far back a look goes at most: an account that was silent or disconnected for longer is not read again whole.</summary>
    private static readonly TimeSpan Furthest = TimeSpan.FromDays(30);

    /// <summary>
    /// A look holds its lane, which the owner's new data needs too, no longer than this. In a simulation of accounts of
    /// 330 pages, never giving it back made the longest wait of new data 779 seconds instead of 347.
    /// </summary>
    public static readonly TimeSpan LongestTurn = TimeSpan.FromSeconds(10);

    /// <summary>
    /// An owner whose last look read no more than this gets the next one in one job, whatever the slice: a slice of an
    /// hour would otherwise cost it 24 requests a day.
    /// </summary>
    public const int FewRecords = 1_000;

    /// <summary>
    /// On how many of the last <see cref="RepeatOver"/> days looks must have found missing records of a type before the
    /// monitor calls it a problem. In a simulation of four weeks, an API that answered with empty lists for up to 60 hours
    /// made two such days at most, and one that showed 2% of its changes up to an hour late, against an overlap of ten
    /// minutes, made seven of seven.
    /// </summary>
    public const int RepeatDays = 3;

    /// <summary>The days <see cref="RepeatDays"/> are counted over, up to yesterday.</summary>
    public const int RepeatOver = 7;

    public static bool IsKey(string? key) => key is not null && key.StartsWith(KeyPrefix, StringComparison.Ordinal);

    /// <summary>The next job of the owner's look, or <c>null</c> when none is due.</summary>
    public static PlannedJob? Plan(string queue, JobOwner owner, JobType type, WindowedRule rule, TypeCoverage seen, DateTimeOffset now)
    {
        if (!rule.Verify || seen.Look is not { } look || look.Outstanding)
            return null;

        // The look reaches up to the start of this day. Windows go on reading the end of a day for as long as they overlap.
        var day = Slots.Day(now - rule.Overlap - After(queue, owner.Key, type.Name));
        if (look.Day == day && look.LookedTo >= day || look.SeenTo >= day)
            return null;

        // Only once every window that reads something before it is done: what is still on its way is not missing.
        if (seen.CompletedTo is not { } completed || completed < day + rule.Overlap || seen.OpenRecurringFrom < day)
            return null;

        // A look starts where the last one that saw a record ended, and its next job where the one before it ended.
        var start = look.Day == day ? look.LookedTo : look.SeenTo > day - Furthest ? look.SeenTo : day - Furthest;

        // One job, or one per slice, the most a job should read. A job that was given up may have been too long.
        var end = look is { Small: true, GivenUp: false } || day - start <= rule.Slice ? day : start + rule.Slice;

        return new PlannedJob(
            owner.Key, owner.LaneOrKey, type.Name, JobMode.Manual, Priorities.Of(JobPriority.Low, type.Priority), start, end,
            $"{KeyPrefix}{Text(day)}/{Text(end)}", RequestedBy: RequestedBy);
    }

    /// <summary>
    /// How long after the end of a day, and the overlap, an owner's look is due: one hour to twenty-three, always the
    /// same for the same owner, so the looks of many owners that share a limit do not all begin at once.
    /// </summary>
    internal static TimeSpan After(string queue, string owner, string type)
    {
        // FNV-1a: string.GetHashCode differs from process to process.
        var hash = 2166136261u;
        foreach (var character in $"{queue}\u001f{owner}\u001f{type}")
            hash = unchecked((hash ^ character) * 16777619u);

        return TimeSpan.FromHours(1) + TimeSpan.FromSeconds(hash % (uint)TimeSpan.FromHours(22).TotalSeconds);
    }

    /// <summary>The day the look a job belongs to reaches up to. All jobs of one look share it.</summary>
    public static DateTimeOffset DayOf(string key) =>
        DateTimeOffset.ParseExact(
            key.AsSpan(KeyPrefix.Length, key.IndexOf('/', StringComparison.Ordinal) - KeyPrefix.Length),
            TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static string Text(DateTimeOffset moment) => moment.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture);
}

/// <summary>Where the second look of one owner and type stands.</summary>
/// <param name="SeenTo">The end of the last job of a look that saw a record. The next look starts here.</param>
/// <param name="LookedTo">How far the latest look has come, whether it saw anything or not.</param>
/// <param name="Day">The day the latest look reaches up to, or <c>null</c> before the first one.</param>
/// <param name="Small">The last look that saw a record read few of them.</param>
/// <param name="Outstanding">A job of a look has not reached an end yet.</param>
/// <param name="GivenUp">A job of a look was given up, and is still kept.</param>
internal sealed record LookState(DateTimeOffset SeenTo, DateTimeOffset LookedTo, DateTimeOffset? Day, bool Small, bool Outstanding, bool GivenUp);

/// <summary>What a second look found: records read, and how many the destination lacked or had in an older version, when that is known.</summary>
internal sealed record LookFound(long Records, long? Missing, long? Outdated);
