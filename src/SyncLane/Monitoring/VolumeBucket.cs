namespace SyncLane;

/// <summary>Which counts to return.</summary>
public sealed record VolumeQuery
{
    /// <summary>The start of the first bucket.</summary>
    public required DateTimeOffset From { get; init; }

    /// <summary>The end, exclusive. Defaults to now.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>Only this queue.</summary>
    public string? Queue { get; init; }

    /// <summary>Only this job type.</summary>
    public string? Type { get; init; }

    /// <summary>The size of a bucket. Default <see cref="VolumeUnit.Hour"/>.</summary>
    public VolumeUnit Unit { get; init; } = VolumeUnit.Hour;

    /// <summary>
    /// One bucket per queue and job type instead of one for all that match. Default <c>false</c>. Set it to compare
    /// <see cref="VolumeBucket.PageTime"/>: some job types always take longer than others, so a time over all of them
    /// changes with which ones ran.
    /// </summary>
    public bool ByType { get; init; }
}

/// <summary>The size of a volume bucket, in UTC.</summary>
public enum VolumeUnit
{
    /// <summary>One hour.</summary>
    Hour,

    /// <summary>One day.</summary>
    Day
}

/// <summary>What happened in one hour or day. Buckets in which nothing happened are left out.</summary>
public sealed record VolumeBucket
{
    /// <summary>The start of the bucket, in UTC.</summary>
    public required DateTimeOffset Start { get; init; }

    /// <summary>The queue counted, when the query asks for <see cref="VolumeQuery.ByType"/>.</summary>
    public string? Queue { get; init; }

    /// <summary>The job type counted, when the query asks for <see cref="VolumeQuery.ByType"/>.</summary>
    public string? Type { get; init; }

    /// <summary>Jobs completed.</summary>
    public long Completed { get; init; }

    /// <summary>Records of the jobs completed.</summary>
    public long Records { get; init; }

    /// <summary>Failed attempts, whatever came of them.</summary>
    public long Failures { get; init; }

    /// <summary>Jobs given up.</summary>
    public long Abandoned { get; init; }

    /// <summary>
    /// Pages finished by the attempts that completed or failed in the bucket. An attempt that was handed back, because the
    /// process stopped, a pause came or a rate budget had to wait, leaves its pages out. Zero for the time before the
    /// application ran a version that counts them.
    /// </summary>
    public long Pages { get; init; }

    /// <summary>
    /// How long the handlers took for those pages, all together; divided by <see cref="Pages"/> it is the time per page.
    /// It holds everything a handler does: waiting for the API and its rate budget, and saving the records.
    /// </summary>
    public TimeSpan PageTime { get; init; }

    /// <summary>
    /// Second looks (<c>verify</c>) finished at the days of this bucket, one per owner and type. A look counts on the last
    /// day it looked at, in that day's first hour, and not on the day it ran, so <see cref="Missing"/> says what was missing
    /// from a day. A look that was given up is not counted.
    /// </summary>
    public long Looks { get; init; }

    /// <summary>
    /// Records those looks stored because the first reading had missed them. <c>null</c> when no look finished, or no
    /// handler could tell.
    /// </summary>
    public long? Missing { get; init; }

    /// <summary>
    /// Records those looks found in an older version than the API's, <c>null</c> as for <see cref="Missing"/>. Usual for a
    /// list filtered by creation date, whose records go on changing after their day.
    /// </summary>
    public long? Outdated { get; init; }
}
