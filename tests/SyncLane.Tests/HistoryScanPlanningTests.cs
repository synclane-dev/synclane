using SyncLane.Planning;
using SyncLane.Tests.Support;

namespace SyncLane.Tests;

/// <summary>When a scan of the whole history is due, and what its next job covers. Pure functions, so no database is needed.</summary>
public class HistoryScanPlanningTests
{
    private static readonly DateTimeOffset Day = new(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Oldest = Day.AddDays(-100);
    private static readonly TimeSpan Quarter = TimeSpan.FromMinutes(15);
    private static readonly JobType Orders = new("orders", 0, typeof(OrderHandler), new WindowedRule(TimeSpan.FromDays(100), TimeSpan.FromDays(1), Quarter, TimeSpan.FromMinutes(5), TimeSpan.Zero, Verify: true));

    [Fact]
    public void A_scan_begins_once_history_has_loaded_and_a_look_was_taken()
    {
        var ready = Seen(null);

        Assert.True(IsDue(ready));
        Assert.False(IsDue(ready with { OpenHistoryTo = Day.AddDays(-50) }));
        Assert.False(IsDue(ready with { CompletedTo = null }));
        Assert.False(IsDue(ready with { InitialFrom = null }));
        Assert.False(IsDue(ready with { Look = null }));
        Assert.False(IsDue(ready with { Look = ready.Look! with { Day = null } }));
        Assert.True(IsDue(ready with { Look = ready.Look! with { Counts = null } }));
        Assert.False(IsDue(ready with { Look = ready.Look! with { Counts = false } }));
        Assert.False(HistoryScan.IsDue(Orders with { Rule = (WindowedRule)Orders.Rule! with { Verify = false } }, ready, Day));

        var start = Plan(ready).Start!;
        Assert.Equal((Oldest, Day.AddHours(-1).AddMinutes(-5)), (start.From, start.To));
        Assert.Equal(Day.AddHours(-9), Plan(ready with { OpenRecurringFrom = Day.AddHours(-9) }).Start!.To);
    }

    /// <summary>One look runs at a time in a queue: the scan of the first type must not hold up the looks of the last.</summary>
    [Fact]
    public void A_scan_goes_after_the_daily_looks_of_every_type()
    {
        var scan = Plan(Seen(Scan())).Job!;
        var evening = Day.AddDays(2);
        var look = SecondLook.Plan("q", new JobOwner("store-1"), Orders with { Priority = 9 }, (WindowedRule)Orders.Rule!, Seen(Scan()) with { CompletedTo = evening }, evening)!;

        Assert.True(look.Priority < scan.Priority);
    }

    /// <summary>The promise the setting makes: at most a fifth more requests, whatever the size of the account.</summary>
    [Theory]
    [InlineData(1, 75)]
    [InlineData(40, 3_000)]
    public void A_scan_rests_five_periods_for_each_page_it_read(int pages, int minutes)
    {
        var due = Day.AddMinutes(minutes);

        Assert.False(IsDue(Seen(Scan() with { Pages = pages }), due.AddSeconds(-1)));
        Assert.True(IsDue(Seen(Scan() with { Pages = pages }), due));
        Assert.False(IsDue(Seen(Scan() with { Pages = pages, Outstanding = true }), due));
    }

    [Theory]
    [InlineData(10, 7)]
    [InlineData(1_920, 100)]
    public void The_next_scan_waits_a_week_or_as_long_as_the_last_one_was_expensive(int pages, int days)
    {
        var ended = Seen(Scan() with { Pages = pages, ReadTo = Day.AddDays(-1) });

        Assert.False(IsDue(ended, Day.AddDays(days).AddSeconds(-1)));
        Assert.True(IsDue(ended, Day.AddDays(days)));
        Assert.Equal(Day, Plan(ended, Day.AddDays(days)).Start!.Before);
    }

    [Fact]
    public void A_job_is_as_long_as_the_last_one_allows_and_never_shorter_than_a_slice()
    {
        Assert.Equal((Oldest, Oldest.AddDays(1)), Window(Scan()));
        Assert.Equal((Oldest, Oldest.AddDays(4)), Window(Scan() with { Step = TimeSpan.FromDays(4) }));
        Assert.Equal((Oldest, Oldest.AddDays(1)), Window(Scan() with { Step = TimeSpan.FromHours(3) }));
        Assert.Equal((Oldest, Day.AddDays(-1)), Window(Scan() with { Step = TimeSpan.FromDays(900) }));

        // One that was given up may have been too long.
        Assert.Equal((Oldest, Oldest.AddDays(1)), Window(Scan() with { Step = TimeSpan.FromDays(4), GivenUp = true }));

        // Windows are cut at whole seconds.
        Assert.Equal((Oldest, Oldest.AddDays(4)), Window(Scan() with { Step = TimeSpan.FromDays(4) + TimeSpan.FromMilliseconds(300) }));
    }

    [Fact]
    public void Windows_that_were_marked_as_loaded_are_not_read()
    {
        JobWindow[] loaded = [new(Oldest, Oldest.AddDays(10)), new(Oldest.AddDays(12), Oldest.AddDays(20)), new(Day.AddDays(-2), Day)];
        var fortnight = Scan() with { Step = TimeSpan.FromDays(14) };

        Assert.Equal((Oldest.AddDays(10), Day.AddDays(-2)), (Plan(Seen(null), loaded: loaded).Start!.From, Plan(Seen(null), loaded: loaded).Start!.To));
        Assert.Equal((Oldest.AddDays(10), Oldest.AddDays(12)), Window(fortnight with { ReadTo = Oldest.AddDays(10) }, loaded));
        Assert.Equal((Oldest.AddDays(20), Oldest.AddDays(34)), Window(fortnight with { ReadTo = Oldest.AddDays(12) }, loaded));

        // Marked while the scan was under way, so that nothing is left of it: the next one begins.
        var (job, start) = Plan(Seen(Scan() with { ReadTo = Day.AddDays(-2) }), loaded: loaded);
        Assert.Null(job);
        Assert.NotNull(start);

        Assert.Equal(default, Plan(Seen(null), loaded: [new(Oldest, Day)]));
    }

    private static ScanState Scan() => new(Day, Day.AddDays(-1), Oldest, Step: null, Pages: 0, Outstanding: false, GivenUp: false);

    private static TypeCoverage Seen(ScanState? scan) => new(true, Oldest, Day, false, false, null, null)
    {
        CompletedTo = Day.AddHours(-1),
        Look = new LookState(Day, Day, Day, Small: false, Outstanding: false, GivenUp: false) { Counts = true, Scan = scan }
    };

    private static bool IsDue(TypeCoverage seen, DateTimeOffset? now = null) => HistoryScan.IsDue(Orders, seen, now ?? Day);

    private static (PlannedJob? Job, ScanStart? Start) Plan(TypeCoverage seen, DateTimeOffset? now = null, JobWindow[]? loaded = null) =>
        HistoryScan.Plan(new JobOwner("store-1"), Orders, seen, loaded ?? [], now ?? Day);

    private static (DateTimeOffset?, DateTimeOffset?) Window(ScanState scan, JobWindow[]? loaded = null)
    {
        var job = Plan(Seen(scan), loaded: loaded).Job!;
        Assert.Equal(scan.At, HistoryScan.BeganAt(job.DedupKey!));
        Assert.Equal((JobMode.Manual, JobPriority.Low), (job.Mode, Priorities.LevelOf(job.Priority)));
        return (job.WindowStart, job.WindowEnd);
    }
}
