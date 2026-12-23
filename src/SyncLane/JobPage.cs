namespace SyncLane;

/// <summary>What a handler reports after one page.</summary>
/// <param name="NextCursor">Where the next page starts, or <c>null</c> when the job is finished.</param>
/// <param name="Processed">How many records this page handled.</param>
public readonly record struct JobPage(string? NextCursor, int Processed)
{
    /// <summary>
    /// For a job with <see cref="Job.IsVerification"/>: how many of the page's records the destination did not have.
    /// Leave it <c>null</c> when that is not known; the records count as looked at all the same.
    /// </summary>
    public int? Missing { get; init; }

    /// <summary>For a job with <see cref="Job.IsVerification"/>: how many the destination had in an older version. <c>null</c> when that is not known.</summary>
    public int? Outdated { get; init; }
}
