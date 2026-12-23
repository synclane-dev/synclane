namespace SyncLane.Planning;

/// <summary>
/// History cut into slices back to the horizon, then one window per period for what came after, and with
/// <paramref name="Verify"/> a second look at each finished day (<see cref="SecondLook"/>).
/// </summary>
internal sealed record WindowedRule(TimeSpan Horizon, TimeSpan Slice, TimeSpan? Every, TimeSpan Overlap, TimeSpan Offset, bool Verify = false)
    : PlanRule(Every, Offset)
{
    public override void Validate(string queue, string type)
    {
        base.Validate(queue, type);
        Require(Horizon >= TimeSpan.Zero, queue, type, "horizon must not be negative");
        Require(Slice > TimeSpan.Zero, queue, type, "slice must be positive");
        Require(Overlap >= TimeSpan.Zero, queue, type, "overlap must not be negative");
        Require(!Verify || Every is not null, queue, type, "verify needs every, since it looks again at what recurring windows read");
    }
}
