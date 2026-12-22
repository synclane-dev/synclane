namespace SyncLane.Cli.Rehearsal;

/// <summary>
/// The kinds of trouble a world can have. A world has all of them; one that is lived again to find out why a record was
/// lost has a single one.
/// </summary>
[Flags]
internal enum Trouble
{
    None = 0,

    /// <summary>A record changes on a page already read, and the ones behind it move up.</summary>
    MovedPages = 1,

    /// <summary>A change shows up after its window was read, as late as the recipe says it can.</summary>
    LateChanges = 2,

    /// <summary>A process freezes with a page in hand and wakes when another has stored newer copies.</summary>
    StalePages = 4,

    /// <summary>What a process or the API goes through and what a retry is for: deaths, deploys, outages, failed and refused requests.</summary>
    Interruptions = 8,

    All = MovedPages | LateChanges | StalePages | Interruptions
}
