using SyncLane.Http;

namespace SyncLane.Cli.Rehearsal;

/// <summary>
/// The settings a recipe is rehearsed with: the ones the application gives its job type and its table, and what follows
/// from them, such as how long the rehearsal lasts on its own clock.
/// </summary>
internal sealed record RehearsalSettings(TimeSpan Every, TimeSpan Overlap, TimeSpan Slice, string KeyedBy, string? VersionedBy)
{
    public const string DefaultKey = "$.id";
    public const string DefaultVersion = "$.updated_at";
    public const int DefaultWindows = 288;

    /// <summary>Enough for every fault to find a run, and no more: each of them reads the whole list.</summary>
    public const int DefaultRuns = 96;

    private const int HistorySlices = 5;
    private static readonly TimeSpan Shortest = TimeSpan.FromHours(6);

    /// <summary>Time for a day-long hole in the API's answers, and for the looks before and after it.</summary>
    private static readonly TimeSpan ShortestWithLooks = TimeSpan.FromDays(7);
    private static readonly TimeSpan Longest = TimeSpan.FromDays(40);
    private static readonly TimeSpan SafeOverlap = TimeSpan.FromMinutes(10);

    /// <summary>Whether the recipe asks for a range of time. One that does not reads the whole list on each run.</summary>
    public bool HasWindow { get; init; } = true;

    /// <summary>Whether the table marks the records the list no longer has.</summary>
    public bool MarkGone { get; init; }

    /// <summary>Whether the job type looks again at finished days (<c>verify</c>).</summary>
    public bool Verify { get; init; }

    /// <summary>How many records exist before the first job: a few slices of history to load while the rest goes on, or a list short enough to be read on each run.</summary>
    public int HistoryRecords => HasWindow ? 5000 : 500;

    /// <summary>How many windows, or runs, a world lasts for.</summary>
    public int Windows { get; init; } = DefaultWindows;

    /// <summary>
    /// How long the rehearsal lasts: enough windows for every fault to meet some, long enough for the faults to fit in,
    /// and at most what can be lived in a few minutes, as every heartbeat of a process is a step of its clock.
    /// </summary>
    public TimeSpan Period => Clamp(Every * Windows, Verify ? ShortestWithLooks : Shortest, Longest);

    public TimeSpan Horizon => Slice * HistorySlices;

    /// <summary>A step of the clock too, so no shorter than the period needs. It decides how fresh data is, never whether it is right.</summary>
    public TimeSpan Poll => Clamp(Every / 15, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));

    public TimeSpan Plan => Clamp(Every / 3, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5));

    /// <summary>
    /// The overlap a recipe is right with: as long as its period when it pages by number, since records move between
    /// pages, and never shorter than the delay it states for changes to show up. Without a window there is none.
    /// </summary>
    public static TimeSpan OverlapFor(HttpRecipe recipe, TimeSpan every)
    {
        if (!RecipeWindow.Of(recipe).Exists)
            return TimeSpan.Zero;

        var lateBy = TimeSpan.FromSeconds(recipe.Window?.LateBy ?? 0);
        var numbered = recipe.Pagination is { Type: PaginationType.Page or PaginationType.Offset };
        return new[] { SafeOverlap, lateBy, numbered ? every : TimeSpan.Zero }.Max();
    }

    private static TimeSpan Clamp(TimeSpan value, TimeSpan least, TimeSpan most) => value < least ? least : value > most ? most : value;
}
