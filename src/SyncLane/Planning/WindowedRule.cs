namespace SyncLane.Planning;

/// <summary>
/// History cut into slices back to the horizon, then one window per period for what came after, and with
/// <paramref name="Verify"/> a second look at each finished day (<see cref="SecondLook"/>). <paramref name="Parallel"/>
/// slices of an owner's history may be read at once.
/// </summary>
internal sealed record WindowedRule(TimeSpan Horizon, TimeSpan Slice, TimeSpan? Every, TimeSpan Overlap, TimeSpan Offset, bool Verify = false, int Parallel = 1)
    : PlanRule(Every, Offset)
{
    /// <summary>More requests at once than this is more than APIs give one account.</summary>
    private const int MostParallel = 100;

    /// <summary>What a lane beside the owner's own ends with, before its number.</summary>
    public const string LaneMark = "/history-";

    /// <summary>
    /// The lane of the slice at <paramref name="index"/>, newest first. The slices are dealt over the owner's own lane, where its new data
    /// runs too, and the lanes beside it. A lane runs one job at a time, so no more than <see cref="Parallel"/> run at once.
    /// </summary>
    public string LaneOf(string lane, int index) => index % Parallel is > 0 and var beside ? $"{lane}{LaneMark}{beside}" : lane;

    public override void Validate(string queue, string type)
    {
        base.Validate(queue, type);
        Require(Horizon >= TimeSpan.Zero, queue, type, "horizon must not be negative");
        Require(Slice > TimeSpan.Zero, queue, type, "slice must be positive");
        Require(Overlap >= TimeSpan.Zero, queue, type, "overlap must not be negative");
        Require(Parallel is >= 1 and <= MostParallel, queue, type, $"parallel must be between 1 and {MostParallel}");
        Require(!Verify || Every is not null, queue, type, "verify needs every, since it looks again at what recurring windows read");
    }
}
