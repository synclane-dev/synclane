namespace SyncLane;

/// <summary>
/// The latest look somebody asked for with <see cref="ISyncLaneMonitor.VerifyAsync"/>: what it reads again and what it has
/// found so far. What the destination lacked is stored as it is found.
/// </summary>
public sealed record Verification
{
    /// <summary>When it was asked for.</summary>
    public required DateTimeOffset AskedAt { get; init; }

    /// <summary>
    /// From when on the data is read again. Once planned, no earlier than the job type's history reaches.
    /// </summary>
    public required DateTimeOffset From { get; init; }

    /// <summary>
    /// Up to where: as far as the regular windows are through with the owner's data, usually a few minutes before now.
    /// <c>null</c> until the planner has made the jobs, within <see cref="SyncLaneOptions.PlanInterval"/>, or later when
    /// the owner's history of that time is still loading.
    /// </summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>
    /// Whether all of it has been read. Until then the counts are those so far. A look with a job that was given up never
    /// finishes; the job is listed with the other problems, and another look can be asked for.
    /// </summary>
    public bool Finished { get; init; }

    /// <summary>Records read. None from a finished look is what a quiet account answers, and an API with a fault too: it confirms nothing.</summary>
    public long Records { get; init; }

    /// <summary>Records the destination did not have. <c>null</c> when the handler cannot tell.</summary>
    public long? Missing { get; init; }

    /// <summary>Records the destination had in an older version. <c>null</c> when the handler cannot tell.</summary>
    public long? Outdated { get; init; }
}
