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

    /// <summary>The API deletes records of a list that is read whole. Not in <see cref="All"/>: only a table that marks what is gone can be right after it.</summary>
    Deletions = 16,

    /// <summary>A list that is read whole comes incomplete, with a 200: empty, only its first page, or without its last few records. The windows of a list read by time are empty for a few hours, and later for more than a day. Not in <see cref="All"/>, as above: only a type that looks again at finished days can be right after it.</summary>
    ShortLists = 32,

    /// <summary>A record is missing from a list for two runs and comes back. Not in <see cref="All"/>, as above.</summary>
    Absences = 64,

    /// <summary>Most of history is empty, with a 200, while it loads. Not in <see cref="All"/>: only a type that reads its history again can be right after it.</summary>
    ShortHistory = 128,

    All = MovedPages | LateChanges | StalePages | Interruptions
}
