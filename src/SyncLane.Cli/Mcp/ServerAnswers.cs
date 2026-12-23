namespace SyncLane.Cli.Mcp;

// What the tools read of a running application's monitor. These types are the list of what may reach the assistant: a
// field the monitor sends and they do not name, such as a job's key or the machine that runs it, is never read. Names and
// texts have types of their own, NameAnswer and TextAnswer, which are dropped while reading unless the settings include
// them. A count an older version does not send stays null, so it is never mistaken for a zero.

internal sealed record PageAnswer<T>
{
    public required IReadOnlyList<T> Items { get; init; }

    public string? NextCursor { get; init; }
}

internal sealed record QueueAnswer
{
    public required string Queue { get; init; }

    public int Owners { get; init; }

    public int? Planners { get; init; }

    public int? Workers { get; init; }

    public int Due { get; init; }

    public DateTimeOffset? DueSince { get; init; }

    public int Postponed { get; init; }

    public int Running { get; init; }

    public int Retrying { get; init; }

    public int Deferred { get; init; }

    public int Abandoned { get; init; }

    public int CompletedLastDay { get; init; }

    public long RecordsLastDay { get; init; }

    public int FailuresLastDay { get; init; }

    public PauseAnswer? Pause { get; init; }
}

internal sealed record PauseAnswer
{
    public required string Queue { get; init; }

    public string? Owner { get; init; }

    public NameAnswer? By { get; init; }

    public TextAnswer? Reason { get; init; }

    public DateTimeOffset PausedAt { get; init; }

    public DateTimeOffset? Until { get; init; }
}

internal sealed record ProblemAnswer
{
    public required string Queue { get; init; }

    public required string Code { get; init; }

    /// <summary>Empty from an application whose SyncLane does not say yet.</summary>
    public IReadOnlyList<string> Types { get; init; } = [];

    public int Jobs { get; init; }

    public int Abandoned { get; init; }

    public int Owners { get; init; }

    public DateTimeOffset LastSeen { get; init; }

    public TextAnswer? Example { get; init; }
}

internal sealed record InstanceAnswer
{
    public required string Application { get; init; }

    public string Role { get; init; } = "";

    public required string Version { get; init; }

    public DateTimeOffset LastHeartbeatAt { get; init; }

    public DateTimeOffset? StoppedAt { get; init; }

    public bool IsAlive { get; init; }

    public IReadOnlyList<string> SharesNameWith { get; init; } = [];
}

internal sealed record SwitchAnswer
{
    public required string Application { get; init; }

    public string Role { get; init; } = "";

    public bool? RunWorkers { get; init; }

    public bool? RunPlanner { get; init; }

    public NameAnswer? By { get; init; }

    public TextAnswer? Reason { get; init; }

    public DateTimeOffset? ChangedAt { get; init; }
}

internal sealed record StorageAnswer
{
    public required IReadOnlyList<TableAnswer> Tables { get; init; }

    public required IReadOnlyList<QueueStorageAnswer> Queues { get; init; }

    public required IReadOnlyList<CleanUpAnswer> CleanUps { get; init; }
}

internal sealed record TableAnswer
{
    public required string Table { get; init; }

    public long EstimatedRows { get; init; }

    public long TotalBytes { get; init; }

    public long DeadRows { get; init; }
}

internal sealed record QueueStorageAnswer
{
    public required string Queue { get; init; }

    public int MissingOwners { get; init; }
}

internal sealed record CleanUpAnswer
{
    public required string Application { get; init; }

    public DateTimeOffset RanAt { get; init; }

    public bool Succeeded { get; init; }
}

internal sealed record FreshnessAnswer
{
    public required string Queue { get; init; }

    public required string Owner { get; init; }

    public NameAnswer? OwnerName { get; init; }

    public required string Type { get; init; }

    public DateTimeOffset? DataUntil { get; init; }

    public DateTimeOffset? LastCompletedAt { get; init; }

    public string? Status { get; init; }

    public string? Code { get; init; }

    public TextAnswer? Error { get; init; }

    public DateTimeOffset? NextRunAt { get; init; }

    public int HistoryTotal { get; init; }

    public int HistoryCompleted { get; init; }

    public bool Paused { get; init; }

    public DateTimeOffset? ListedAt { get; init; }

    public LookAnswer? LastLook { get; init; }

    public VerificationAnswer? LastVerification { get; init; }
}

internal sealed record VerificationAnswer
{
    public DateTimeOffset AskedAt { get; init; }

    public DateTimeOffset From { get; init; }

    public DateTimeOffset? To { get; init; }

    public bool Finished { get; init; }

    public long Records { get; init; }

    public long? Missing { get; init; }

    public long? Outdated { get; init; }
}

internal sealed record LookAnswer
{
    public DateTimeOffset LookedAt { get; init; }

    public DateTimeOffset LookedTo { get; init; }

    public bool Finished { get; init; }

    public long Records { get; init; }

    public long? Missing { get; init; }

    public long? Outdated { get; init; }
}

internal sealed record BudgetAnswer
{
    public required string Budget { get; init; }

    public required string Key { get; init; }

    public double? Rate { get; init; }

    public DateTimeOffset? PausedUntil { get; init; }

    public DateTimeOffset? LastThrottledAt { get; init; }

    public double? LimitedTo { get; init; }
}

internal sealed record JobAnswer
{
    public required long Id { get; init; }

    public required string Queue { get; init; }

    public required string Owner { get; init; }

    public NameAnswer? OwnerName { get; init; }

    public required string Type { get; init; }

    public required string Mode { get; init; }

    public required string Status { get; init; }

    public NameAnswer? RequestedBy { get; init; }

    public DateTimeOffset? WindowStart { get; init; }

    public DateTimeOffset? WindowEnd { get; init; }

    public long ProcessedCount { get; init; }

    public int AttemptCount { get; init; }

    public ErrorAnswer? Error { get; init; }

    public DateTimeOffset NextRunAt { get; init; }

    public DateTimeOffset? HeartbeatAt { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }
}

internal sealed record ActionAnswer
{
    public required DateTimeOffset At { get; init; }

    public required string Action { get; init; }

    public string? Queue { get; init; }

    public string? Owner { get; init; }

    /// <summary>Can hold a job's key or an error's first words, depending on the action: never shown as it is.</summary>
    public string? Target { get; init; }

    public int Changed { get; init; }

    public NameAnswer? By { get; init; }

    public TextAnswer? Reason { get; init; }
}

internal sealed record VolumeAnswer
{
    public required DateTimeOffset Start { get; init; }

    /// <summary>Only in an answer by type, and only from an application that can give one.</summary>
    public string? Queue { get; init; }

    public string? Type { get; init; }

    public long Completed { get; init; }

    public long Records { get; init; }

    public long Failures { get; init; }

    public long Abandoned { get; init; }

    public long Pages { get; init; }

    public TimeSpan PageTime { get; init; }
}
