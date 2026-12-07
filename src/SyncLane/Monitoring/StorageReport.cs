namespace SyncLane;

/// <summary>
/// How much room SyncLane's tables take and whether its clean-up keeps them small: what <see cref="ISyncLaneMonitor.GetStorageAsync"/>
/// returns. Row counts are PostgreSQL's own estimates, so reading this never counts a table.
/// </summary>
public sealed record StorageReport
{
    /// <summary>Every table of the schema, the largest first.</summary>
    public required IReadOnlyList<TableStorage> Tables { get; init; }

    /// <summary>Per queue, the oldest rows the clean-up has yet to delete.</summary>
    public required IReadOnlyList<QueueStorage> Queues { get; init; }

    /// <summary>The latest clean-up of each application that ran one, by application.</summary>
    public required IReadOnlyList<CleanUpRun> CleanUps { get; init; }

    /// <summary>
    /// How long an owner its queue's owner source no longer lists counts as missing: 90 days, long enough that an account
    /// paused or between contracts is not counted.
    /// </summary>
    public static TimeSpan MissingAfter { get; } = TimeSpan.FromDays(90);

    /// <summary>The retention periods set from the monitor (<see cref="ISyncLaneMonitor.SetRetentionAsync"/>), by application.</summary>
    public IReadOnlyList<RetentionInfo> Retention { get; init; } = [];
}

/// <summary>
/// The retention periods an operator set for one application. A null period keeps what the application's settings say
/// (<see cref="SyncLaneOptions.KeepCompletedJobs"/>, <see cref="SyncLaneOptions.KeepAbandonedJobs"/>).
/// </summary>
public sealed record RetentionInfo
{
    /// <summary>The application, as its instances register.</summary>
    public required string Application { get; init; }

    /// <summary>How long completed recurring and manual jobs stay; <c>null</c> keeps the application's setting.</summary>
    public TimeSpan? KeepCompletedJobs { get; init; }

    /// <summary>How long abandoned manual jobs stay outside ordered queues; <c>null</c> keeps the application's setting.</summary>
    public TimeSpan? KeepAbandonedJobs { get; init; }

    /// <summary>Who set it.</summary>
    public required string By { get; init; }

    /// <summary>Why it was set.</summary>
    public required string Reason { get; init; }

    /// <summary>When it was last set.</summary>
    public DateTimeOffset ChangedAt { get; init; }
}

/// <summary>One table of the schema: its size and what PostgreSQL knows of its dead rows.</summary>
public sealed record TableStorage
{
    /// <summary>The table's name, without the schema.</summary>
    public required string Table { get; init; }

    /// <summary>How many rows PostgreSQL estimates the table holds, as of its last analyze; 0 before the first.</summary>
    public long EstimatedRows { get; init; }

    /// <summary>The table's size on disk with its indexes and TOAST data, in bytes.</summary>
    public long TotalBytes { get; init; }

    /// <summary>
    /// Rows deleted or updated whose space vacuum has not reclaimed yet. A number that stays large next to
    /// <see cref="EstimatedRows"/> means autovacuum does not keep up (see operations.md, "Keeping the table small").
    /// </summary>
    public long DeadRows { get; init; }

    /// <summary>When the table was last vacuumed, by autovacuum or by hand; <c>null</c> if never since statistics reset.</summary>
    public DateTimeOffset? LastVacuumAt { get; init; }
}

/// <summary>The oldest rows of one queue that the clean-up keeps for now.</summary>
public sealed record QueueStorage
{
    /// <summary>The queue.</summary>
    public required string Queue { get; init; }

    /// <summary>
    /// When the oldest completed recurring or manual job still in the table completed; <c>null</c> when there is none.
    /// Much older than <see cref="SyncLaneOptions.KeepCompletedJobs"/> means the clean-up is not running for this queue.
    /// </summary>
    public DateTimeOffset? OldestCompletedAt { get; init; }

    /// <summary>
    /// When the oldest abandoned manual job still in the table was given up; <c>null</c> when there is none. Ordered
    /// queues keep theirs until someone skips them (<see cref="SyncLaneOptions.KeepAbandonedJobs"/>).
    /// </summary>
    public DateTimeOffset? OldestAbandonedAt { get; init; }

    /// <summary>
    /// Owners the queue's owner source has not listed for <see cref="StorageReport.MissingAfter"/>: most likely accounts
    /// that left, whose rows stay until you call <see cref="ISyncLane.ForgetOwnerAsync"/>. 0 for a queue that only
    /// receives jobs by hand. Nothing is deleted on its own.
    /// </summary>
    public int MissingOwners { get; init; }
}

/// <summary>The latest clean-up of one application: when it ran, whether it finished, and what it deleted.</summary>
public sealed record CleanUpRun
{
    /// <summary>The application, as its instances register.</summary>
    public required string Application { get; init; }

    /// <summary>When the clean-up ran. Instances that run the planner clean up when it comes on and then every hour.</summary>
    public DateTimeOffset RanAt { get; init; }

    /// <summary>Whether every step finished. A failed step is tried again within the hour; the log says why.</summary>
    public bool Succeeded { get; init; }

    /// <summary>Completed recurring and manual jobs deleted, older than <see cref="SyncLaneOptions.KeepCompletedJobs"/>.</summary>
    public int CompletedDeleted { get; init; }

    /// <summary>Abandoned manual jobs deleted, given up longer ago than <see cref="SyncLaneOptions.KeepAbandonedJobs"/>.</summary>
    public int AbandonedDeleted { get; init; }

    /// <summary>Rate buckets deleted that nobody used for 30 days.</summary>
    public int BucketsDeleted { get; init; }

    /// <summary>The kind of the first failure, such as <c>NpgsqlException</c>; <c>null</c> when it succeeded. The log has the details.</summary>
    public string? Failure { get; init; }

    /// <summary>The period completed jobs were kept for in this clean-up; <c>null</c> when they were all kept.</summary>
    public TimeSpan? KeepCompletedJobs { get; init; }

    /// <summary>The period abandoned manual jobs were kept for in this clean-up; <c>null</c> when they were all kept.</summary>
    public TimeSpan? KeepAbandonedJobs { get; init; }
}
