namespace SyncLane;

/// <summary>
/// Jobs that fail for the same reason: one decision instead of a row each. With the code
/// <see cref="SyncErrorCodes.RecordsKeepMissing"/> nothing failed and <see cref="Jobs"/> is 0: second looks (<c>verify</c>)
/// found records missing on several of the last days, and <see cref="Example"/> says which setting to change.
/// </summary>
public sealed record ProblemGroup
{
    /// <summary>The queue.</summary>
    public required string Queue { get; init; }

    /// <summary>The error code, such as <c>SL5106</c>, or the exception's type for errors of your own handlers.</summary>
    public required string Code { get; init; }

    /// <summary>The job types affected.</summary>
    public IReadOnlyList<string> Types { get; init; } = [];

    /// <summary>Failing, deferred and abandoned jobs with this code.</summary>
    public int Jobs { get; init; }

    /// <summary>How many of them are abandoned and wait for a requeue.</summary>
    public int Abandoned { get; init; }

    /// <summary>
    /// Owners affected. For <see cref="SyncErrorCodes.RecordsKeepMissing"/>, those whose latest look found records missing,
    /// which can be none on a good day.
    /// </summary>
    public int Owners { get; init; }

    /// <summary>When the oldest of them last changed, or the first day that lacked records.</summary>
    public DateTimeOffset FirstSeen { get; init; }

    /// <summary>When the newest of them last changed, or the last day that lacked records.</summary>
    public DateTimeOffset LastSeen { get; init; }

    /// <summary>The error text of the newest one, or what to change when records keep missing.</summary>
    public string? Example { get; init; }
}
