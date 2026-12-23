using SyncLane.Http;

namespace SyncLane.Cli.Rehearsal;

/// <summary>What a world lost when it had one kind of trouble only.</summary>
internal sealed record Finding(Trouble Trouble, WorldEnd End);

/// <summary>
/// Finds out why a world lost records, by living it again with one kind of trouble at a time, and which settings would
/// have kept them.
/// </summary>
/// <remarks>
/// With one at a time and not with one left out: two wrong settings lose records in two ways, and leaving either out
/// still loses some, so neither would be found.
/// </remarks>
internal static class Diagnosis
{
    /// <summary>Windows of a world that is lived again: a third of the first one still meets every fault.</summary>
    public const int Windows = 96;

    /// <summary>The kinds of trouble the world had, each of which may be the cause.</summary>
    public static IEnumerable<Trouble> Suspects(Hazards hazards)
    {
        if (hazards.MovedPages > 0)
            yield return Trouble.MovedPages;

        if (hazards.LateChanges > 0)
            yield return Trouble.LateChanges;

        if (hazards.StalePages > 0)
            yield return Trouble.StalePages;

        yield return Trouble.Interruptions;
    }

    /// <summary>
    /// The kinds of trouble that lose records alone. One that loses fewer than a tenth of what another does is left out:
    /// a short overlap also loses the odd record when a process dies between two pages, and naming that as a second
    /// reason would send the reader looking for a second mistake.
    /// </summary>
    public static Trouble Causes(IReadOnlyList<Finding> findings)
    {
        var most = findings.Max(finding => finding.End.Wrong);
        return findings.Where(finding => finding.End.Wrong > 0 && finding.End.Wrong * 10 >= most)
            .Aggregate(Trouble.None, (causes, finding) => causes | finding.Trouble);
    }

    /// <summary>
    /// The settings to try against the causes, or <c>null</c> when they are the ones already used. Without a cause each
    /// setting is tried that differs from the recommended one.
    /// </summary>
    public static RehearsalSettings? Remedy(HttpRecipe recipe, RehearsalSettings settings, Trouble causes)
    {
        if (causes == Trouble.None)
            causes = Trouble.All;

        var remedy = settings;
        var overlap = RehearsalSettings.OverlapFor(recipe, settings.Every);
        if ((causes & ~Trouble.StalePages) != Trouble.None && settings.Overlap < overlap)
            remedy = remedy with { Overlap = overlap };

        if ((causes & ~(Trouble.MovedPages | Trouble.LateChanges)) != Trouble.None && settings.VersionedBy is null)
            remedy = remedy with { VersionedBy = RehearsalSettings.DefaultVersion };

        return remedy == settings ? null : remedy;
    }

    /// <summary>
    /// Whether the recipe reads its history by page number from the first page to the last. Each slice of history is read
    /// once, so what moves under that reader is lost whatever the settings are; SyncLane reads it from the last page to
    /// the first instead when the recipe sends the end of the window and does not ask for the other order.
    /// </summary>
    public static bool ReadsHistoryForward(HttpRecipe recipe) =>
        recipe.Pagination is { Type: PaginationType.Page or PaginationType.Offset } paging
        && RecipeWindow.Of(recipe) is { Exists: true, HasEnd: var hasEnd } && (!hasEnd || paging.Order == PageOrder.Forward);

    /// <summary>
    /// Whether the recipe is what has to change. Its text says so, and a world may not: all that such a recipe loses can be
    /// in one slice, and a job that fails once on the way reads its slice again from the first page and finds it. So when
    /// no kind of trouble loses a record alone, the recipe is still the first thing to mend, not SyncLane.
    /// </summary>
    public static bool RecipeIsToMend(HttpRecipe recipe, Trouble causes) =>
        (causes == Trouble.None || causes.HasFlag(Trouble.MovedPages)) && ReadsHistoryForward(recipe);
}
