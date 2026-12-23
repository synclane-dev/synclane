using System.Globalization;
using SyncLane.Http;

namespace SyncLane.Cli.Rehearsal;

/// <summary>
/// What <c>synclane rehearse</c> writes. It counts what was tried and names what was assumed, since a rehearsal that
/// passes says no more than that.
/// </summary>
internal sealed class RehearsalReport(HttpRecipe recipe, RehearsalSettings settings, TextWriter output)
{
    public void Start(int worlds)
    {
        output.WriteLine(
            $"Rehearsing {recipe.Name}: every {Length(settings.Every)}, {(settings.HasWindow ? $"overlap {Length(settings.Overlap)}" : "the whole list each time")}, {Length(settings.Period)} on its own clock, in {Worlds(worlds)}. " +
            "No request goes to the real API.");
        output.WriteLine();
    }

    public void World(int seed, WorldEnd end, TimeSpan took) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"World {seed}  {Outcome(end),-40} {took.TotalSeconds:0} s"));

    public void Verdict(IReadOnlyList<WorldEnd> ends)
    {
        output.WriteLine();
        if (ends[^1].IsClean)
        {
            output.WriteLine($"PASSED   No record was lost or left old, of {Count(ends.Sum(end => end.Records))} with {Count(ends.Sum(end => end.Changes))} changes.");
        }
        else
        {
            output.WriteLine($"FAILED   {Outcome(ends[^1])}, of {Count(ends[^1].Records)} records.");
            output.WriteLine("         A rehearsal is made hard on purpose: this is no forecast of how many a real year would lose.");
        }

        var givenUp = ends.SelectMany(end => end.GivenUp).Distinct().ToList();
        if (givenUp.Count > 0)
            output.WriteLine($"Gave up  Jobs were abandoned: {string.Join(", ", givenUp)}. docs/errors.md says why.");

        output.WriteLine();
    }

    public void Searching(int seed) => output.WriteLine($"Looking for the cause: World {seed} again, a third as long, with one kind of trouble at a time.");

    public void Alone(Trouble trouble, WorldEnd end) => output.WriteLine($"         {Name(trouble),-52} {Outcome(end)}");

    public void Trying(RehearsalSettings remedy)
    {
        output.WriteLine();
        output.WriteLine($"Trying {Changed(remedy)}, with all of the trouble again.");
    }

    public void Why(Trouble causes)
    {
        output.WriteLine();
        if (causes == Trouble.None)
        {
            output.WriteLine(Diagnosis.RecipeIsToMend(recipe, causes)
                ? "Why      No kind of trouble lost a record alone this time. The recipe can lose them all the same, by the way it reads history."
                : "Why      Not found: no kind of trouble loses a record alone.");
            return;
        }

        var title = "Why";
        foreach (var cause in Enum.GetValues<Trouble>().Where(cause => cause is not (Trouble.None or Trouble.All) && causes.HasFlag(cause)))
        {
            output.WriteLine($"{title,-8} {Explanation(cause)}");
            title = "";
        }
    }

    /// <summary>A setting is named as the fix only when it was tried and nothing was lost with it.</summary>
    public void Fix(Trouble causes, RehearsalSettings? remedy, IReadOnlyList<WorldEnd> tried)
    {
        if (remedy is null || !tried[^1].IsClean)
        {
            output.WriteLine(remedy is null
                ? "Fix      None is known: these are the settings SyncLane recommends for this recipe."
                : $"Fix      None is known. {Changed(remedy)} was tried and is not enough: {Outcome(tried[^1])}.");
            if (Diagnosis.RecipeIsToMend(recipe, causes))
            {
                output.WriteLine("         No setting can: each slice of history is read once, by page number, from the first page to the last, and what moves meanwhile is skipped.");
                output.WriteLine(recipe.Pagination!.Order == PageOrder.Forward
                    ? "         Leave \"order\": \"forward\" out of the recipe if the API allows it. SyncLane then reads history from the last page to the first, which skips nothing."
                    : "         Send {{window.end}} too if the API takes an end. SyncLane then reads history from the last page to the first, which skips nothing.");
                output.WriteLine("         If the list can be sorted by when records changed, oldest first, type changeTime is right as well, and so is a cursor.");
            }
            else
            {
                output.WriteLine("         That points at SyncLane or at the rehearsal itself, not at your recipe. Please report it with the lines above.");
            }

            output.WriteLine();
            return;
        }

        output.WriteLine($"Fix      {Changed(remedy)}. Tried in {Worlds(tried.Count)}: nothing was lost or left old.");
        if (settings.VersionedBy is null && remedy.VersionedBy is { } version)
            output.WriteLine($"         Name the field in which your records carry the time of their change, or a number that grows with it; {version} is only what the twin calls it.");

        output.WriteLine();
        Settings("Use", remedy);
    }

    /// <summary>The arguments of the registration, as code: exactly what was rehearsed.</summary>
    public void Settings(string title, RehearsalSettings used)
    {
        output.WriteLine(used.HasWindow
            ? $"{title,-8} .Windowed<HttpRecipeHandler>(..., slice: {Code(used.Slice)}, every: {Code(used.Every)}, overlap: {Code(used.Overlap)})"
            : $"{title,-8} .Snapshot<HttpRecipeHandler>(..., every: {Code(used.Every)})");
        var identity = (used.KeyedBy == RehearsalSettings.DefaultKey ? "" : $".KeyedBy(\"{used.KeyedBy}\")") + (used.VersionedBy is { } version ? $".VersionedBy(\"{version}\")" : "");
        if (identity.Length > 0)
            output.WriteLine($"         .WriteToPostgres(..., table => table{identity})");

        output.WriteLine();
    }

    /// <summary>What happened in the worlds, what never did, and what was taken for granted.</summary>
    public void Circumstances(IReadOnlyList<WorldEnd> ends)
    {
        var hazards = ends.Select(end => end.Hazards).Aggregate((one, other) => one + other);
        var tried = Tried(hazards);
        output.WriteLine("Tried");
        foreach (var (what, times, _) in tried.Where(hazard => hazard.Times > 0))
            output.WriteLine($"  {Count(times),5}  {what}");

        output.WriteLine($"  {Count(ends.Count * RehearsedWorld.ApiOutages),5}  API outages of two minutes");
        output.WriteLine($"  {Count(ends.Count * RehearsedWorld.LoweredLimits),5}  spells in which the API allowed less than it says");
        output.WriteLine($"  {Count(hazards.Deploys),5}  deploys, with two processes side by side");
        if (tried.Exists(hazard => hazard.Times == 0))
        {
            output.WriteLine("Not tried, so not known");
            foreach (var (what, _, why) in tried.Where(hazard => hazard.Times == 0))
                output.WriteLine($"         {what}: {why}");
        }

        output.WriteLine();
        output.WriteLine(recipe.Window?.LateBy is { } lateBy and > 0
            ? $"Assumed  Changes can show up in the list up to {lateBy} s late, as window.lateBy says."
            : "Assumed  Changes show up in the list at once. If the API's documentation says otherwise, add window.lateBy.");
        output.WriteLine("         The list is sorted by when a record changed, oldest first.");
        if (!settings.HasWindow)
            output.WriteLine("         Each run reads the whole list, so what one run misses the next one has.");

        if (recipe.Pagination?.Type is PaginationType.NextUrl or PaginationType.LinkHeader)
            output.WriteLine("         The next page's URL marks a place in the list. If yours holds a page number, such as page=2, records can be skipped: write the recipe with type page.");

        if (recipe.Pagination is { Type: PaginationType.Cursor, FromLastRecord: { } property })
            output.WriteLine($"         A page after a record's {property} goes on from where that record was, even if it changed since.");

        output.WriteLine($"         Records have their key at {settings.KeyedBy}{(settings.VersionedBy is { } version ? $" and the time of their change at {version}" : "")}.");
        output.WriteLine("Not here Whether the real API works as the recipe says: 'synclane test' asks it. Credentials, deleted records and several accounts.");
    }

    /// <summary>What can lose a record, how often it happened, and what it means when it never did.</summary>
    private List<(string What, int Times, string WhyNot)> Tried(Hazards hazards)
    {
        const string NoPage = "no process held a page at the right moment; a shorter --every gives it more";
        return
        [
            (Name(Trouble.MovedPages), hazards.MovedPages, recipe.Pagination is null ? "the recipe reads one page" : NoPage),
            (Name(Trouble.LateChanges), hazards.LateChanges,
                !settings.HasWindow ? "each run reads the whole list again, so the next one has such a change" : recipe.Window?.LateBy is > 0 ? "every window was read later than window.lateBy after its end" : "the recipe states no window.lateBy"),
            (Name(Trouble.StalePages), hazards.StalePages, NoPage),
            ("processes killed with a page in hand", hazards.Kills, NoPage),
            ("database outages with a page in hand", hazards.DatabaseOutages, NoPage)
        ];
    }

    private static string Worlds(int count) => count == 1 ? "1 world" : $"{count} worlds";

    private static string Name(Trouble trouble) => trouble switch
    {
        Trouble.MovedPages => "pages that moved under the reader",
        Trouble.LateChanges => "changes that showed up after their window was read",
        Trouble.StalePages => "frozen processes that woke with an old page",
        _ => "kills, deploys, outages and refused requests"
    };

    private string Explanation(Trouble cause) => cause switch
    {
        Trouble.MovedPages => "The API pages by number. A record that changed on a page already read moved the ones behind it up, so the next page began one too far, and no later window read the skipped one again.",
        Trouble.LateChanges => $"A change can show up in the list {recipe.Window?.LateBy} s after it was made. Its window had been read by then, and no later window reached back to it.",
        Trouble.StalePages => "A process froze with a page in hand and wrote it when it woke, over newer copies that another process had stored. Without a version the table cannot tell which copy is newer.",
        _ => "A process or the API was interrupted while a window was read, and what the interruption left out was not read again."
    };

    /// <summary>The settings that differ from the ones asked for, as a person would say them.</summary>
    private string Changed(RehearsalSettings remedy) => string.Join(" and ", new[]
    {
        remedy.Overlap != settings.Overlap ? $"overlap {Length(remedy.Overlap)} instead of {Length(settings.Overlap)}" : null,
        remedy.VersionedBy != settings.VersionedBy ? "a version for each record" : null
    }.Where(change => change is not null));

    private static string Outcome(WorldEnd end) => end.IsClean
        ? "clean"
        : string.Join(", ", new[] { (end.Lost, "lost"), (end.Old, "left old"), (end.Extra, "that the API never had") }.Where(part => part.Item1 > 0).Select(part => $"{Count(part.Item1)} {part.Item2}"));

    private static string Count(int number) => number.ToString("N0", CultureInfo.InvariantCulture);

    private static string Length(TimeSpan length) => string.Create(CultureInfo.InvariantCulture, $"{Whole(length).Amount}{Whole(length).Unit}");

    private static string Code(TimeSpan length) => Whole(length) is var (amount, unit) && amount == 0
        ? "TimeSpan.Zero"
        : string.Create(CultureInfo.InvariantCulture, $"TimeSpan.From{unit switch { 'd' => "Days", 'h' => "Hours", 'm' => "Minutes", _ => "Seconds" }}({amount})");

    private static (long Amount, char Unit) Whole(TimeSpan length) => length switch
    {
        { Ticks: 0 } => (0, 's'),
        _ when length.Ticks % TimeSpan.TicksPerDay == 0 => (length.Ticks / TimeSpan.TicksPerDay, 'd'),
        _ when length.Ticks % TimeSpan.TicksPerHour == 0 => (length.Ticks / TimeSpan.TicksPerHour, 'h'),
        _ when length.Ticks % TimeSpan.TicksPerMinute == 0 => (length.Ticks / TimeSpan.TicksPerMinute, 'm'),
        _ => (length.Ticks / TimeSpan.TicksPerSecond, 's')
    };
}
