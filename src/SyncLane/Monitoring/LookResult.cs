namespace SyncLane;

/// <summary>
/// What a second look at an owner's finished days found (<c>verify</c>). What it lacked is stored already; the numbers say
/// how much the first reading had missed.
/// </summary>
public sealed record LookResult
{
    /// <summary>When the look last read a page.</summary>
    public required DateTimeOffset LookedAt { get; init; }

    /// <summary>The data has been read a second time up to here.</summary>
    public required DateTimeOffset LookedTo { get; init; }

    /// <summary>Whether the look has read all it had to. Until then the counts are those of its first pages.</summary>
    public bool Finished { get; init; }

    /// <summary>
    /// Records read. None is what a quiet account answers, and an API with a fault too, so it confirms nothing: the next
    /// look covers the same days again.
    /// </summary>
    public long Records { get; init; }

    /// <summary>Records the destination did not have. <c>null</c> when the handler cannot tell.</summary>
    public long? Missing { get; init; }

    /// <summary>
    /// Records the destination had in an older version. <c>null</c> when the handler cannot tell. Usual for a list filtered
    /// by creation date, whose records go on changing after their day.
    /// </summary>
    public long? Outdated { get; init; }
}
