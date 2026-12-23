namespace SyncLane.Planning;

/// <summary>What already exists for one owner and one type. Coverage counts every planned job, whatever its status.</summary>
/// <param name="HasInitial">An initial job exists.</param>
/// <param name="InitialFrom">The oldest point the initial windows reach back to.</param>
/// <param name="CoveredTo">The newest point any window reaches.</param>
/// <param name="AnyOutstanding">A job of the type has not reached an end yet.</param>
/// <param name="RecurringOutstanding">A recurring job of the type has not reached an end yet.</param>
/// <param name="LastPlannedAt">When the newest job of the type was created.</param>
/// <param name="LastRecurringAt">When the newest recurring job of the type was created.</param>
/// <param name="AbandonedFrom">The oldest start of the recurring windows that were given up.</param>
/// <param name="Abandoned">The recurring jobs that were given up. The next recurring job replaces them.</param>
internal sealed record TypeCoverage(
    bool HasInitial,
    DateTimeOffset? InitialFrom,
    DateTimeOffset? CoveredTo,
    bool AnyOutstanding,
    bool RecurringOutstanding,
    DateTimeOffset? LastPlannedAt,
    DateTimeOffset? LastRecurringAt,
    DateTimeOffset? AbandonedFrom = null,
    IReadOnlyList<long>? Abandoned = null)
{
    public static readonly TypeCoverage None = new(false, null, null, false, false, null, null);

    /// <summary>
    /// How far the windows reached before the newest one was planned: where the newest window's new part starts. Empty
    /// until a second window is planned, and for summaries an older version wrote.
    /// </summary>
    public DateTimeOffset? CoveredBefore { get; init; }

    /// <summary>How far the owner's completed windows reach.</summary>
    public DateTimeOffset? CompletedTo { get; init; }

    /// <summary>The oldest start of the recurring windows that are not completed, given-up ones included.</summary>
    public DateTimeOffset? OpenRecurringFrom { get; init; }

    /// <summary>The newest end of the slices of history still to load. What lies before it is on its way, not missing.</summary>
    public DateTimeOffset? OpenHistoryTo { get; init; }

    /// <summary>Where the second look stands. <c>null</c> until the first planning round of a type that takes one.</summary>
    public LookState? Look { get; init; }
}
