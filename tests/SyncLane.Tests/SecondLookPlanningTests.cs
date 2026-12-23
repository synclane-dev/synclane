using SyncLane.Planning;
using SyncLane.Tests.Support;

namespace SyncLane.Tests;

/// <summary>When a second look at finished days is due, and what it covers. Pure functions, so no database is needed.</summary>
public class SecondLookPlanningTests
{
    private static readonly DateTimeOffset Day = new(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly JobOwner Owner = new("store-1");
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    [Fact]
    public void A_look_covers_what_came_after_the_last_one_that_saw_a_record()
    {
        // Two looks got an empty list, so the day before the first of them is confirmed by nothing yet.
        var seen = Seen() with { Look = Look() with { SeenTo = Day.AddDays(-3) } };

        var look = Plan(seen, Day.AddHours(24))!;

        Assert.Equal((Day.AddDays(-3), Day), (look.WindowStart, look.WindowEnd));
        Assert.Equal((JobMode.Manual, JobPriority.Low, "verify"), (look.Mode, Priorities.LevelOf(look.Priority), look.RequestedBy));
        Assert.True(SecondLook.IsKey(look.DedupKey));
        Assert.Equal(Day, SecondLook.DayOf(look.DedupKey!));
    }

    [Fact]
    public void A_look_goes_back_thirty_days_at_most()
    {
        var seen = Seen() with { Look = Look() with { SeenTo = Day.AddDays(-90), Small = true } };

        Assert.Equal(Day.AddDays(-30), Plan(seen, Day.AddHours(24))!.WindowStart);
    }

    [Fact]
    public void No_look_is_planned_while_something_of_the_day_is_still_on_its_way()
    {
        var evening = Day.AddHours(24);

        Assert.NotNull(Plan(Seen(), evening));
        Assert.Null(Plan(Seen() with { CompletedTo = Day.AddMinutes(4) }, evening));
        Assert.Null(Plan(Seen() with { OpenRecurringFrom = Day.AddMinutes(-1) }, evening));
        Assert.NotNull(Plan(Seen() with { OpenRecurringFrom = Day }, evening));
        Assert.Null(Plan(Seen() with { CompletedTo = null }, evening));
        Assert.Null(Plan(Seen() with { Look = Look() with { Outstanding = true } }, evening));
        Assert.Null(Plan(Seen() with { Look = Look() with { Day = Day, LookedTo = Day } }, evening));
        Assert.Null(Plan(Seen() with { Look = null }, evening));
        Assert.Null(Plan(Seen(), evening, verify: false));
    }

    [Fact]
    public void A_look_somebody_asked_for_reads_up_to_what_the_windows_are_through_with()
    {
        var asked = new LookAsk(Day.AddHours(10), Day.AddDays(-3).AddHours(10), "ayse");
        var seen = Seen() with { CompletedTo = Day.AddHours(9), InitialFrom = Day.AddDays(-60), Look = Look() with { Small = true, Ask = asked } };

        var look = Asked(seen)!;

        Assert.Equal((asked.From, Day.AddHours(9).AddMinutes(-5)), (look.From, look.To));
        Assert.Equal((look.From, look.To), (look.Jobs.Min(job => job.WindowStart), look.Jobs.Max(job => job.WindowEnd)));
        Assert.All(look.Jobs, job => Assert.Equal(asked.At, SecondLook.AskedAt(job.DedupKey!)));

        Assert.Equal(Day.AddHours(2), Asked(seen with { OpenRecurringFrom = Day.AddHours(2) })!.To);
        Assert.Equal(Day.AddDays(-1), Asked(seen with { InitialFrom = Day.AddDays(-1) })!.From);
        Assert.Null(Asked(seen with { OpenHistoryTo = Day.AddDays(-1) }));
        Assert.NotNull(Asked(seen with { OpenHistoryTo = Day.AddDays(-5) }));
        Assert.Null(Asked(seen with { CompletedTo = null }));
        Assert.Null(Asked(seen with { Look = Look() }));
        Assert.Empty(Asked(seen with { CompletedTo = Day.AddDays(-9) })!.Jobs);
    }

    [Fact]
    public void A_large_owner_s_look_is_cut_into_slices_that_two_planners_cut_alike()
    {
        var asked = new LookAsk(Day.AddHours(10), Day.AddDays(-7).AddHours(10), null);
        var seen = Seen() with { CompletedTo = Day.AddHours(9), InitialFrom = Day.AddDays(-60), Look = Look() with { Ask = asked } };

        var first = Asked(seen, slice: Hour)!;
        var second = Asked(seen with { CompletedTo = Day.AddHours(9).AddMinutes(1) }, slice: Hour)!;

        Assert.All(first.Jobs, job => Assert.True(job.WindowEnd - job.WindowStart <= Hour));
        Assert.Equal(first.Jobs.Select(job => job.DedupKey), second.Jobs.Select(job => job.DedupKey));
        Assert.Equal(first.Jobs.Count, first.Jobs.Select(job => job.DedupKey).Distinct().Count());
        Assert.InRange(Asked(seen with { Look = Look() with { Small = true, Ask = asked } }, slice: Hour)!.Jobs.Count, 1, 2);
    }

    private static AskedPlan? Asked(TypeCoverage seen, TimeSpan? slice = null)
    {
        var type = SecondLookTests.Orders(every: Hour, slice: slice).Types.Single();
        return SecondLook.PlanAsked(Owner, type, (WindowedRule)type.Rule!, seen);
    }

    [Fact]
    public void Looks_are_spread_over_the_day_and_an_owner_keeps_its_time()
    {
        var times = Enumerable.Range(1, 1000).Select(n => SecondLook.After("stores", $"store-{n}", "orders")).ToList();

        Assert.All(times, time => Assert.InRange(time, Hour, 23 * Hour));
        Assert.All(times.GroupBy(time => time.Hours), hour => Assert.InRange(hour.Count(), 20, 80));
        Assert.Equal(times[6], SecondLook.After("stores", "store-7", "orders"));

        var due = Day + TimeSpan.FromMinutes(5) + SecondLook.After("stores", Owner.Key, "orders");
        Assert.Null(Plan(Seen(), due.AddSeconds(-1)));
        Assert.NotNull(Plan(Seen(), due));
    }

    /// <summary>An overlap of a day or more reads the end of a day until long after midnight, and the looks still come, each a day later.</summary>
    [Fact]
    public void A_long_overlap_delays_the_looks_and_does_not_stop_them()
    {
        var overlap = TimeSpan.FromHours(30);

        // Each day at noon, with the looks as far as the day before left them.
        var ends = Enumerable.Range(3, 5).Select(day =>
        {
            var now = Day.AddDays(day).AddHours(12);
            var before = Look() with { SeenTo = Day.AddDays(day - 3), LookedTo = Day.AddDays(day - 3), Day = Day.AddDays(day - 3) };
            return Plan(Seen() with { CompletedTo = now.AddMinutes(-15), Look = before }, now, overlap: overlap)?.WindowEnd;
        });

        Assert.Equal(Enumerable.Range(2, 5).Select(day => (DateTimeOffset?)Day.AddDays(day)), ends);
    }

    [Fact]
    public void A_look_is_cut_into_slices_unless_the_last_one_was_small()
    {
        var evening = Day.AddHours(24);

        Assert.Equal((Day.AddDays(-1), Day.AddDays(-1).AddHours(1)), Window(Look()));
        Assert.Equal((Day.AddDays(-1), Day), Window(Look() with { Small = true }));

        // Its next job goes on where the last one ended, though that one saw nothing.
        Assert.Equal((Day.AddHours(-20), Day.AddHours(-19)), Window(Look() with { Day = Day, LookedTo = Day.AddHours(-20) }));
        Assert.Equal((Day.AddMinutes(-30), Day), Window(Look() with { Day = Day, LookedTo = Day.AddMinutes(-30) }));

        // One job was more than it could be, so the day is read in slices after all.
        Assert.Equal((Day.AddDays(-1), Day.AddDays(-1).AddHours(1)), Window(Look() with { Small = true, GivenUp = true }));

        // The whole day that was given up and the last slice in its place end alike, and are two jobs.
        Assert.NotEqual(
            Plan(Seen() with { Look = Look() with { Small = true } }, evening, slice: Hour)!.DedupKey,
            Plan(Seen() with { Look = Look() with { Small = true, GivenUp = true, Day = Day, LookedTo = Day.AddHours(-1) } }, evening, slice: Hour)!.DedupKey);

        (DateTimeOffset?, DateTimeOffset?) Window(LookState look)
        {
            var job = Plan(Seen() with { Look = look }, evening, slice: Hour)!;
            return (job.WindowStart, job.WindowEnd);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Verify_on_an_ordered_queue_or_without_every_stops_the_start(bool ordered, bool recurring)
    {
        var exception = Assert.Throws<SyncLaneException>(() => SecondLookTests.Orders(ordered, recurring ? Hour : null).Validate());

        Assert.Equal(SyncErrorCodes.JobTypeSettingInvalid, Assert.Single(exception.Errors).Code);
        Assert.Contains("verify", exception.Message, StringComparison.Ordinal);
    }

    private static TypeCoverage Seen() => new(true, Day.AddDays(-30), Day.AddDays(4), false, false, null, null) { CompletedTo = Day.AddHours(20), Look = Look() };

    private static LookState Look() => new(Day.AddDays(-1), Day.AddDays(-1), Day.AddDays(-1), Small: false, Outstanding: false, GivenUp: false);

    private static PlannedJob? Plan(TypeCoverage seen, DateTimeOffset now, bool verify = true, TimeSpan? overlap = null, TimeSpan? slice = null)
    {
        var rule = new WindowedRule(TimeSpan.FromDays(30), slice ?? TimeSpan.FromDays(30), TimeSpan.FromMinutes(15), overlap ?? TimeSpan.FromMinutes(5), TimeSpan.Zero, verify);
        return SecondLook.Plan("stores", Owner, new JobType("orders", 0, typeof(OrderHandler), rule), rule, seen, now);
    }
}
