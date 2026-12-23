namespace SyncLane.Cli.Rehearsal;

/// <summary>
/// How often each thing that can lose a record really happened. A rehearsal that passes says no more than what it
/// tried, so what never happened is reported as not tried.
/// </summary>
internal sealed record Hazards
{
    /// <summary>A record changed on a page already read, and the ones behind it moved up before the next page was asked for.</summary>
    public int MovedPages { get; init; }

    /// <summary>A change inside a window showed up in the list only after the window had been read.</summary>
    public int LateChanges { get; init; }

    /// <summary>A process froze with a page in hand and woke when another had stored newer copies of its records.</summary>
    public int StalePages { get; init; }

    /// <summary>A process was killed with a page in hand.</summary>
    public int Kills { get; init; }

    /// <summary>The database went away from a process with a page in hand.</summary>
    public int DatabaseOutages { get; init; }

    public int Deploys { get; init; }

    /// <summary>The API deleted a record.</summary>
    public int Deletions { get; init; }

    /// <summary>A list that is read whole came incomplete, with a 200, or one read by time came empty though it was not.</summary>
    public int ShortLists { get; init; }

    /// <summary>A record was missing from the list for two runs and came back.</summary>
    public int Absences { get; init; }

    public static Hazards operator +(Hazards one, Hazards other) => new()
    {
        MovedPages = one.MovedPages + other.MovedPages,
        LateChanges = one.LateChanges + other.LateChanges,
        StalePages = one.StalePages + other.StalePages,
        Kills = one.Kills + other.Kills,
        DatabaseOutages = one.DatabaseOutages + other.DatabaseOutages,
        Deletions = one.Deletions + other.Deletions,
        ShortLists = one.ShortLists + other.ShortLists,
        Absences = one.Absences + other.Absences,
        Deploys = one.Deploys + other.Deploys
    };
}
