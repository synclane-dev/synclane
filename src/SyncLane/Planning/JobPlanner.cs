namespace SyncLane.Planning;

/// <summary>
/// Compares the jobs an owner should have with the jobs it has and returns what is missing.
/// It has no state and no early exit, so it can be called any number of times with the same result.
/// </summary>
internal static class JobPlanner
{
    public static List<PlannedJob> Plan(QueueOptions queue, JobOwner owner, Func<string, TypeCoverage> coverageOf, DateTimeOffset now)
    {
        var missing = new List<PlannedJob>();

        foreach (var type in queue.Types)
        {
            var seen = coverageOf(type.Name);

            if (type.Rule is SnapshotRule snapshot)
                PlanSnapshot(missing, owner, type, snapshot, seen, now);
            else if (type.Rule is WindowedRule windowed)
            {
                PlanWindowed(missing, owner, type, windowed, seen, now);
                if (SecondLook.Plan(queue.Name, owner, type, windowed, seen, now) is { } look)
                    missing.Add(look);
            }
        }

        return missing;
    }

    private static void PlanSnapshot(List<PlannedJob> missing, JobOwner owner, JobType type, SnapshotRule rule, TypeCoverage seen, DateTimeOffset now)
    {
        var outstanding = seen.AnyOutstanding;

        if (!seen.HasInitial)
        {
            missing.Add(Planned(owner, type, JobMode.Initial, null, DedupKeys.InitialSnapshot));
            outstanding = true;
        }

        if (rule.Every is not { } every || outstanding)
            return;

        var period = Slots.Period(now, every, rule.Offset);
        if (IsBefore(seen.LastPlannedAt, period))
            missing.Add(Planned(owner, type, JobMode.Recurring, null, DedupKeys.Recurring(period)) with { Replaces = seen.Abandoned });
    }

    private static void PlanWindowed(List<PlannedJob> missing, JobOwner owner, JobType type, WindowedRule rule, TypeCoverage seen, DateTimeOffset now)
    {
        var today = Slots.Day(now);
        var coveredTo = seen.CoveredTo;

        foreach (var (index, window) in Slots.Backfill(seen.InitialFrom ?? today, today - rule.Horizon, rule.Slice).Index())
        {
            missing.Add(Planned(owner, type, JobMode.Initial, window, DedupKeys.InitialWindow(window.Start)) with { Lane = rule.LaneOf(owner.LaneOrKey, index) });
            if (coveredTo is null || window.End > coveredTo)
                coveredTo = window.End;
        }

        if (rule.Every is not { } every || seen.RecurringOutstanding)
            return;

        var period = Slots.Period(now, every, rule.Offset);
        var from = coveredTo ?? now - every;
        var until = Slots.WholeSeconds(now);

        // Windows that were given up are loaded again by this one, so the data they missed is not lost.
        var start = from - rule.Overlap;
        if (seen.AbandonedFrom is { } missed && missed < start)
            start = missed;

        // An overlap of at least the period asks for every record to be read in two windows. A window planned late is
        // longer than the overlap, and the records its pages skipped would be read once, so this one reads it all again.
        if (rule.Overlap >= every && seen.CoveredBefore is { } before && before < start)
            start = before;

        if (!IsBefore(seen.LastRecurringAt, period) || until <= from)
            return;

        // A window longer than a slice is what a slice was declared to avoid: a first window that starts at midnight, or
        // one after an outage, can hold more pages than one job may read, and a job given up there would hand the same
        // window to the next one. It is cut on a fixed grid instead, newest first, so what is new is read first.
        var longest = rule.Slice > every ? rule.Slice : every;
        if (until - start <= longest + rule.Overlap)
        {
            missing.Add(Planned(owner, type, JobMode.Recurring, new JobWindow(start, until), DedupKeys.Recurring(period)) with { Replaces = seen.Abandoned });
            return;
        }

        var newest = true;
        foreach (var part in Slots.Split(start, until, longest))
        {
            missing.Add(newest
                ? Planned(owner, type, JobMode.Recurring, part, DedupKeys.Recurring(period)) with { Replaces = seen.Abandoned }
                : Planned(owner, type, JobMode.Recurring, part, DedupKeys.RecurringPart(period, part.Start)));
            newest = false;
        }
    }

    private static bool IsBefore(DateTimeOffset? last, DateTimeOffset period) =>
        last is null || last < period;

    private static PlannedJob Planned(JobOwner owner, JobType type, JobMode mode, JobWindow? window, string key) =>
        new(owner.Key, owner.LaneOrKey, type.Name, mode, Priorities.Of(owner.Priority, type.Priority), window?.Start, window?.End, key);
}
