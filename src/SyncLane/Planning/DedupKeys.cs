using System.Globalization;

namespace SyncLane.Planning;

/// <summary>The keys that make planned jobs unique for their owner and type.</summary>
internal static class DedupKeys
{
    public const string InitialSnapshot = "initial";

    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    public static string InitialWindow(DateTimeOffset windowStart) => $"initial:{Format(windowStart)}";

    public static string Recurring(DateTimeOffset periodStart) => $"recurring:{Format(periodStart)}";

    /// <summary>An older part of a recurring window that was cut because it was longer than a slice.</summary>
    public static string RecurringPart(DateTimeOffset periodStart, DateTimeOffset partStart) =>
        $"recurring:{Format(periodStart)}/{Format(partStart)}";

    public static bool IsRecurringPart(string? key) => key is not null && key.StartsWith("recurring:", StringComparison.Ordinal) && key.Contains('/');

    /// <summary>What the window of history that was loaded elsewhere starts its key with.</summary>
    public const string LoadedPrefix = "loaded:";

    public static string Loaded(DateTimeOffset start, DateTimeOffset end) => $"{LoadedPrefix}{Format(start)}/{Format(end)}";

    /// <summary>What every job made by a sync-now starts with; the rest only keeps it unique.</summary>
    public const string SyncNowPrefix = "sync-now:";

    public static string SyncNow(Guid id) => $"{SyncNowPrefix}{id:N}";

    public static string Format(DateTimeOffset moment) =>
        moment.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture);
}
