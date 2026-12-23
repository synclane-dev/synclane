namespace SyncLane;

/// <summary>A declared queue as packages and tools see it: read-only, taken after validation.</summary>
/// <param name="Name">The queue's name.</param>
/// <param name="JobTypes">Its job types, in the order they were declared.</param>
public sealed record QueueDescription(string Name, IReadOnlyList<JobTypeDescription> JobTypes);

/// <summary>A declared job type as packages and tools see it.</summary>
/// <param name="Name">The job type, as written to the <c>type</c> column.</param>
/// <param name="Handler">The handler that runs its pages.</param>
public sealed record JobTypeDescription(string Name, Type Handler)
{
    /// <summary>How often the planner adds a job of this type, or <c>null</c> when it adds none on a schedule.</summary>
    public TimeSpan? Every { get; init; }

    /// <summary>For a windowed type, how far each recurring window starts before the last one ended; otherwise <c>null</c>.</summary>
    public TimeSpan? Overlap { get; init; }

    /// <summary>Whether a windowed type looks again at each finished day.</summary>
    public bool Verify { get; init; }

    /// <summary>How many slices of one owner's history a windowed type reads at once; otherwise 1.</summary>
    public int Parallel { get; init; } = 1;
}
