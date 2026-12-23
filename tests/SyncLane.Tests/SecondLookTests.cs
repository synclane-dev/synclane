using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SyncLane.Planning;
using SyncLane.Running;
using SyncLane.Telemetry;
using SyncLane.Tests.Support;

namespace SyncLane.Tests;

/// <summary>The second look a windowed type with <c>verify</c> takes at finished days.</summary>
public class SecondLookTests : PostgresTest
{
    private const string Worker = "w";
    private static readonly DateTimeOffset Day = new(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly JobOwner Owner = new("store-1");
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private readonly ManualClock _clock = new(Day.AddHours(9));
    private readonly LogLines _logs = new();

    [PostgresFact]
    public async Task A_type_looks_from_the_day_it_starts_with_verify_and_once_for_each_day_after()
    {
        // Day 0: the history and the first windows; the looks begin here.
        await LiveUntilAsync(Day.AddHours(23));
        Assert.Empty(await LooksAsync());

        await LiveUntilAsync(Day.AddDays(3));

        var looks = await LooksAsync();
        Assert.Equal([(Day.AddHours(9), Day.AddDays(1)), (Day.AddDays(1), Day.AddDays(2))], looks.Select(look => (look.WindowStart!.Value, look.WindowEnd!.Value)));
        Assert.All(looks, look => Assert.Equal(JobStatus.Completed, look.Status));
    }

    [PostgresFact]
    public async Task What_a_look_found_is_added_up_over_its_pages_and_said_in_the_log()
    {
        await LiveUntilAsync(Day.AddDays(1));
        var handler = new ScriptedHandler((job, _) => Task.FromResult(job switch
        {
            { IsVerification: false } => new JobPage(null, 10),
            { Cursor: null } => new JobPage("2", 100) { Missing = 3, Outdated = 0 },
            _ => new JobPage(null, 50) { Missing = 1, Outdated = 2 }
        }));

        await LiveUntilAsync(Day.AddDays(2), handler);

        Assert.Equal("150 records, 4 missing, 2 outdated", await FoundAsync());
        Assert.Contains(_logs.Lines, line => line.Level == LogLevel.Warning && line.Text.Contains("of 150 records, 4 were missing", StringComparison.Ordinal));

        await LiveUntilAsync(Day.AddDays(3));
        Assert.Equal("10 records, unknown missing, unknown outdated", await FoundAsync());
    }

    [PostgresFact]
    public async Task An_empty_look_is_followed_by_one_that_covers_its_day_again()
    {
        await LiveUntilAsync(Day.AddDays(1));
        await LiveUntilAsync(Day.AddDays(2), new ScriptedHandler((_, _) => Task.FromResult(new JobPage(null, 0))));
        await LiveUntilAsync(Day.AddDays(3));

        Assert.Equal(
            [(Day.AddHours(9), Day.AddDays(1)), (Day.AddHours(9), Day.AddDays(2))],
            (await LooksAsync()).Select(look => (look.WindowStart!.Value, look.WindowEnd!.Value)));
    }

    /// <summary>
    /// A quiet night says nothing about the day after it: an owner of 24,000 records a day never gets a job longer than
    /// a slice, not after an API that answered with empty lists either, and one of 240 gets one job a day.
    /// </summary>
    [PostgresTheory]
    [InlineData(1_000, 24)]
    [InlineData(10, 1)]
    public async Task A_large_owner_never_gets_a_look_longer_than_a_slice(int anHour, int jobsADay)
    {
        var handler = new ScriptedHandler((job, _) => Task.FromResult(new JobPage(null, job.IsVerification && !IsBlind() ? Records(job) : 0)));

        await LiveUntilAsync(Day.AddDays(8), handler, slice: Hour, step: TimeSpan.FromMinutes(15));

        var looks = await LooksAsync();
        var perLook = looks.GroupBy(look => SecondLook.DayOf(look.DedupKey!)).OrderBy(look => look.Key).Select(look => look.Count()).ToList();
        Assert.Equal(jobsADay, perLook[^1]);
        Assert.Equal(Day.AddDays(7), looks.Max(look => look.WindowEnd));
        if (jobsADay > 1)
            Assert.All(looks, look => Assert.True(look.WindowEnd - look.WindowStart <= Hour, $"{look.WindowStart} - {look.WindowEnd}"));

        // The two days of empty lists were read again once the API had recovered, from where the last records were seen.
        Assert.Equal(2, looks.Count(look => look.WindowStart <= Day.AddDays(3).AddHours(12) && look.WindowEnd > Day.AddDays(3).AddHours(12) && look.ProcessedCount == 0));
        Assert.Contains(looks, look => look.WindowStart <= Day.AddDays(3).AddHours(12) && look.WindowEnd > Day.AddDays(3).AddHours(12) && look.ProcessedCount > 0);

        bool IsBlind() => _clock.GetUtcNow() >= Day.AddDays(4) && _clock.GetUtcNow() < Day.AddDays(6);

        // Nothing changes at night.
        int Records(Job job)
        {
            var records = 0;
            for (var at = job.WindowStart!.Value; at < job.WindowEnd; at += Hour)
                records += at.Hour < 6 ? 0 : anHour;
            return records;
        }
    }

    /// <summary>
    /// What stopped an owner's sync for good in a rehearsal: the job of a dead worker still reads as running, and the
    /// rule that lets one look run at a time took it for another one.
    /// </summary>
    [PostgresFact]
    public async Task One_look_runs_at_a_time_and_one_whose_worker_died_is_taken_over()
    {
        await EnqueueAsync(Noon, LookJob("a"), LookJob("b"));

        var first = await LeaseAsync(Worker, Noon, TimeSpan.FromMinutes(1));
        var second = await LeaseAsync("other", Noon, TimeSpan.FromMinutes(1));
        var afterDeath = await LeaseAsync("other", Noon.AddMinutes(2), TimeSpan.FromMinutes(1));

        Assert.NotNull(first);
        Assert.Null(second);
        Assert.Equal(first.Id, afterDeath!.Id);
    }

    [PostgresFact]
    public async Task A_dead_look_is_taken_over_while_another_one_runs()
    {
        await EnqueueAsync(Noon, LookJob("a"), LookJob("b"));
        var dead = (await LeaseAsync(Worker, Noon, TimeSpan.FromMinutes(1)))!;
        await ExecuteAsync($"UPDATE {Schema}.jobs SET status = 'running', leased_by = 'x', lease_expires_at = '{Noon.AddHours(1):O}' WHERE id <> {dead.Id}");

        Assert.Equal(dead.Id, (await LeaseAsync("other", Noon.AddMinutes(2)))!.Id);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_long_look_lets_new_data_of_its_owner_go_first_between_two_pages(bool asked)
    {
        var time = new Pages(Noon);
        await EnqueueAsync(Noon, asked
            ? LookJob("a") with { DedupKey = $"{SecondLook.AskedPrefix}1/2026-03-08T12:00:00Z", Priority = Priorities.Of(JobPriority.Normal, 0) }
            : LookJob("a"));
        var look = (await LeaseAsync(Worker, Noon))!;
        await EnqueueAsync(Noon, Planned("a", key: "recurring:1", mode: JobMode.Recurring, windowStart: Noon.AddHours(-1), windowEnd: Noon));
        var handler = new ScriptedHandler((job, _) =>
        {
            time.Advance(TimeSpan.FromSeconds(4));
            return Task.FromResult(new JobPage($"{job.ProcessedCount + 100}", 100));
        });

        await Runner(handler, time).RunAsync(Orders(), look, Worker, CancellationToken.None);

        var waiting = await JobAsync(look.Id);
        Assert.Equal((JobStatus.Pending, 300L, 0), (waiting.Status, waiting.ProcessedCount, waiting.AttemptCount));
        Assert.Equal("300", waiting.Cursor);
        Assert.Equal(JobMode.Recurring, (await LeaseAsync(Worker, time.GetUtcNow()))!.Mode);
    }

    [PostgresFact]
    public async Task A_waiting_look_does_not_make_its_queue_look_late()
    {
        await EnqueueAsync(Noon, LookJob("a"));
        var monitor = MonitorTests.MonitorFor(Store, Schema, new ManualClock(Noon.AddHours(5)));

        var before = Assert.Single((await monitor.GetOverviewAsync()).GetValueOrThrow());
        await EnqueueAsync(Noon, Planned("b", key: "recurring:1", mode: JobMode.Recurring, windowStart: Noon.AddHours(-1), windowEnd: Noon));
        var after = Assert.Single((await monitor.GetOverviewAsync()).GetValueOrThrow());

        Assert.Equal((null, (DateTimeOffset?)Noon), (before.DueSince, after.DueSince));
    }

    /// <summary>
    /// The case the entry is for: a list that shows every change half an hour late against an overlap of five minutes
    /// lacks records day after day, nothing fails, and only a longer overlap ends it.
    /// </summary>
    [PostgresFact]
    public async Task Records_missing_day_after_day_are_a_problem_that_names_overlap_until_a_longer_one_ends_it()
    {
        var api = new LateList(_clock, TimeSpan.FromMinutes(30));
        await LiveUntilAsync(Day.AddDays(3), api.Handler);
        Assert.Empty(await ProblemsAsync());

        await LiveUntilAsync(Day.AddDays(5), api.Handler);

        var problem = Assert.Single(await ProblemsAsync());
        Assert.Equal((Queue, SyncErrorCodes.RecordsKeepMissing, 0, 0, 1), (problem.Queue, problem.Code, problem.Jobs, problem.Abandoned, problem.Owners));
        Assert.Equal(["orders"], problem.Types);
        Assert.Equal((Day, Day.AddDays(3)), (problem.FirstSeen, problem.LastSeen));
        Assert.Contains("raise overlap", problem.Example);
        Assert.Empty((await Monitor().GetProblemsAsync("another")).GetValueOrThrow());

        await LiveUntilAsync(Day.AddDays(12), api.Handler, overlap: Hour);

        Assert.Empty(await ProblemsAsync());
        Assert.Equal((true, 0L), ((await FreshnessAsync()).LastLook!.Finished, (await FreshnessAsync()).LastLook!.Missing));
        Assert.Equal(api.Shown, api.Stored);
    }

    /// <summary>One bad day is the API's, not the settings': the records come back and nobody is told to change anything.</summary>
    [PostgresFact]
    public async Task An_api_that_was_empty_once_is_counted_on_its_day_and_is_no_problem()
    {
        var api = new LateList(_clock, TimeSpan.Zero) { EmptyFrom = Day.AddDays(2).AddHours(20), EmptyTo = Day.AddDays(4).AddHours(8) };

        await LiveUntilAsync(Day.AddDays(8), api.Handler);

        Assert.Empty(await ProblemsAsync());
        var missing = (await DaysAsync()).Where(day => day.Missing > 0).ToList();
        Assert.InRange(missing.Count, 1, 2);
        Assert.Equal(api.Shown, api.Stored);
    }

    [PostgresFact]
    public async Task What_the_looks_of_all_owners_found_is_counted_once_on_the_day_they_looked_at()
    {
        var handler = new ScriptedHandler((job, _) => Task.FromResult(new JobPage(null, 2_000)
        {
            Missing = job.IsVerification && job.Owner == "store-1" ? 1 : null
        }));

        await LiveUntilAsync(Day.AddDays(3), handler, slice: TimeSpan.FromHours(6), owners: [Owner, new("store-2")]);

        // Day 1 was read in four slices: a look counts once, with what all its slices found.
        var day = Assert.Single(await DaysAsync(), bucket => bucket.Start == Day.AddDays(1));
        Assert.Equal((2L, 4L, (long?)null), (day.Looks, day.Missing, day.Outdated));
        Assert.Equal(0, (await DaysAsync()).Single(bucket => bucket.Start == Day.AddDays(2)).Looks);
    }

    [PostgresFact]
    public async Task An_owner_nobody_looked_at_again_does_not_read_as_complete()
    {
        await LiveUntilAsync(Day.AddHours(23));
        Assert.Null((await FreshnessAsync()).LastLook);

        await LiveUntilAsync(Day.AddDays(2), new ScriptedHandler((job, _) => Task.FromResult(new JobPage(null, job.IsVerification ? 0 : 10))));

        var empty = (await FreshnessAsync()).LastLook!;
        Assert.Equal((true, 0L, Day.AddDays(1)), (empty.Finished, empty.Records, empty.LookedTo));

        await ExecuteAsync($"UPDATE {Schema}.looks SET day = '{Day.AddDays(2):O}', records = 7, missing = 2, outdated = 1");

        var going = Assert.Single(Assert.Single((await Monitor().GetFreshnessOwnersAsync(new FreshnessOwnerQuery { Queues = [Queue] })).Items).Rows).LastLook!;
        Assert.Equal((false, 7L, (long?)2, (long?)1), (going.Finished, going.Records, going.Missing, going.Outdated));
    }

    /// <summary>
    /// What the call is for: the API answered with empty lists this morning, a customer misses a record, and the daily
    /// look comes tomorrow.
    /// </summary>
    [PostgresFact]
    public async Task A_look_somebody_asks_for_brings_this_morning_s_records_and_leaves_the_daily_look_alone()
    {
        var api = new LateList(_clock, TimeSpan.Zero) { EmptyFrom = Day.AddDays(3).AddHours(8), EmptyTo = Day.AddDays(3).AddHours(11) };
        await LiveUntilAsync(Day.AddDays(3).AddHours(14), api.Handler);
        var daily = await DailyAsync();
        var counted = (await DaysAsync()).Sum(day => day.Looks);

        var asked = (await VerifyAsync(by: "ayse")).GetValueOrThrow();
        Assert.Equal((_clock.GetUtcNow(), _clock.GetUtcNow().AddDays(-7), (DateTimeOffset?)null, false), (asked.AskedAt, asked.From, asked.To, asked.Finished));
        await LiveUntilAsync(Day.AddDays(3).AddHours(15), api.Handler);

        var found = (await FreshnessAsync()).LastVerification!;
        Assert.True(found.Finished);
        // Three windows were empty; each next one, once the API answered again, brought back its last five minutes.
        Assert.InRange(found.Missing!.Value, 15, 18);
        Assert.Equal(Day.AddDays(3).AddHours(13).AddMinutes(-5), found.To);
        Assert.Equal(0, api.LackingBefore(Day.AddDays(3).AddHours(12)));
        Assert.All((await LooksAsync()).Where(look => SecondLook.IsAsked(look.DedupKey!)), look =>
            Assert.Equal(("ayse", JobPriority.Normal, JobStatus.Completed), (look.RequestedBy, look.PriorityLevel, look.Status)));
        Assert.Equal((daily, counted), (await DailyAsync(), (await DaysAsync()).Sum(day => day.Looks)));
        Assert.Contains((await Monitor().GetActionsAsync(new ActionQuery())).Items, action => (action.Action, action.By, action.Target) == ("verify", "ayse", "orders"));
    }

    [PostgresFact]
    public async Task While_a_look_is_under_way_another_call_returns_it_and_afterwards_a_new_one_begins()
    {
        await LiveUntilAsync(Day.AddDays(1));

        var calls = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => VerifyAsync()));
        Assert.Single(calls.Select(call => call.GetValueOrThrow().AskedAt).Distinct());

        var queue = Orders(every: Hour);
        await new QueuePlanner(Store, _clock).PlanAsync(queue, [Owner], CancellationToken.None);
        var planned = (await VerifyAsync(Day)).GetValueOrThrow();
        Assert.Equal((calls[0].Value!.AskedAt, false), (planned.AskedAt, planned.Finished));
        Assert.NotNull(planned.To);

        await LiveUntilAsync(Day.AddDays(1).AddHours(1));
        Assert.True((await FreshnessAsync()).LastVerification!.Finished);
        Assert.NotEqual(planned.AskedAt, (await VerifyAsync()).GetValueOrThrow().AskedAt);
        Assert.Single((await Monitor().GetActionsAsync(new ActionQuery { Limit = 1 })).Items);
    }

    /// <summary>A record of a slice of history that has not been read is on its way, and must not be told as missing.</summary>
    [PostgresFact]
    public async Task A_look_waits_for_the_history_it_covers()
    {
        await LiveUntilAsync(Day.AddDays(1));
        await ExecuteAsync($"UPDATE {Schema}.jobs SET status = 'failed', completed_at = NULL, next_run_at = '{Day.AddDays(9):O}' WHERE mode = 'initial'");

        await VerifyAsync();
        await LiveUntilAsync(Day.AddDays(1).AddHours(3));
        Assert.Null((await FreshnessAsync()).LastVerification!.To);

        await ExecuteAsync($"UPDATE {Schema}.jobs SET next_run_at = '{_clock.GetUtcNow():O}' WHERE mode = 'initial'");
        await LiveUntilAsync(Day.AddDays(1).AddHours(6));
        Assert.True((await FreshnessAsync()).LastVerification!.Finished);
    }

    [PostgresFact]
    public async Task A_look_with_a_job_that_was_given_up_never_reads_as_finished_and_its_leftovers_do_not_count_in_the_next()
    {
        await LiveUntilAsync(Day.AddDays(1));
        await VerifyAsync();
        await LiveUntilAsync(Day.AddDays(1).AddHours(1), new ScriptedHandler((job, _) => job.IsVerification
            ? throw new JobAbandonedException("no")
            : Task.FromResult(new JobPage(null, 10))));

        Assert.False((await FreshnessAsync()).LastVerification!.Finished);
        var leftover = (await LooksAsync()).First(look => look.Status == JobStatus.Abandoned);

        await VerifyAsync();
        await LiveUntilAsync(Day.AddDays(1).AddHours(2));
        var second = (await FreshnessAsync()).LastVerification!;
        Assert.True(second.Finished);

        await Monitor().RequeueJobAsync(leftover.Id);
        await LiveUntilAsync(Day.AddDays(1).AddHours(3));
        Assert.Equal(JobStatus.Completed, (await JobAsync(leftover.Id)).Status);
        Assert.Equal(second, (await FreshnessAsync()).LastVerification);
    }

    [PostgresFact]
    public async Task A_look_somebody_asked_for_that_is_stuck_does_not_stop_the_daily_ones()
    {
        await LiveUntilAsync(Day.AddDays(1));
        await VerifyAsync();
        await new QueuePlanner(Store, _clock).PlanAsync(Orders(every: Hour), [Owner], CancellationToken.None);
        await ExecuteAsync($"UPDATE {Schema}.jobs SET status = 'failed', next_run_at = '{Day.AddDays(9):O}' WHERE dedup_key LIKE '{SecondLook.AskedPrefix}%'");

        await LiveUntilAsync(Day.AddDays(3));

        Assert.False((await FreshnessAsync()).LastVerification!.Finished);
        Assert.Equal(Day.AddDays(2), (await FreshnessAsync()).LastLook!.LookedTo);
    }

    [PostgresFact]
    public async Task A_look_that_cannot_be_made_says_why()
    {
        await LiveUntilAsync(Day.AddDays(1));
        await ExecuteAsync($"INSERT INTO {Schema}.coverage (queue, owner, type) VALUES ('{Queue}', 'store-1', 'products')");
        var now = _clock.GetUtcNow();

        Assert.Equal(SyncErrorCodes.OwnerTypeNotPlanned, (await Monitor().VerifyAsync(Queue, "nobody", "orders")).Error!.Code);
        Assert.Equal(SyncErrorCodes.TypeNotVerified, (await Monitor().VerifyAsync(Queue, "store-1", "products")).Error!.Code);
        Assert.Equal(SyncErrorCodes.VerifyFromInvalid, (await VerifyAsync(now)).Error!.Code);
        Assert.Equal(SyncErrorCodes.VerifyFromInvalid, (await VerifyAsync(now.AddDays(-31))).Error!.Code);
        Assert.Null((await FreshnessAsync("orders")).LastVerification);
        Assert.True((await VerifyAsync(now.AddDays(-30).AddMinutes(-1))).Succeeded);
    }

    private Task<SyncResult<Verification>> VerifyAsync(DateTimeOffset? from = null, string? by = null) => Monitor().VerifyAsync(Queue, Owner.Key, "orders", from, by);

    private Task<string?> DailyAsync() => ScalarAsync<string>(
        $"SELECT concat_ws('|', seen_to, looked_to, small, day, looked_at, records, missing, outdated) FROM {Schema}.looks");

    private ISyncLaneMonitor Monitor() => MonitorTests.MonitorFor(Store, Schema, _clock);

    private async Task<IReadOnlyList<ProblemGroup>> ProblemsAsync() => (await Monitor().GetProblemsAsync()).GetValueOrThrow();

    private async Task<OwnerFreshness> FreshnessAsync(string type = "orders") =>
        Assert.Single((await Monitor().GetFreshnessAsync(new FreshnessQuery())).Items, row => row.Type == type);

    private async Task<IReadOnlyList<VolumeBucket>> DaysAsync() =>
        (await Monitor().GetVolumeAsync(new VolumeQuery { From = Day, Unit = VolumeUnit.Day })).GetValueOrThrow();

    /// <summary>A list with a change every ten minutes that shows each one late, and the table its records go to.</summary>
    private sealed class LateList(ManualClock clock, TimeSpan late)
    {
        private static readonly TimeSpan Between = TimeSpan.FromMinutes(10);

        private readonly HashSet<DateTimeOffset> _stored = [];

        public DateTimeOffset? EmptyFrom { get; init; }

        public DateTimeOffset? EmptyTo { get; init; }

        /// <summary>Looks begin with the type's first round: what history missed before it is not theirs to find.</summary>
        private static readonly DateTimeOffset Begin = Day.AddHours(9);

        /// <summary>Changes of the days that were looked at by now.</summary>
        public int Shown => (int)((clock.GetUtcNow().AddDays(-2) - Begin) / Between);

        public int Stored => _stored.Count(at => at >= Begin && at < clock.GetUtcNow().AddDays(-2));

        /// <summary>Changes since the day began that are not in the table.</summary>
        public int LackingBefore(DateTimeOffset end) =>
            Enumerable.Range(0, (int)((end - Begin) / Between)).Count(n => !_stored.Contains(Begin + n * Between));

        public ScriptedHandler Handler => new((job, _) =>
        {
            var now = clock.GetUtcNow();
            var (records, missing) = (0, 0);
            for (var at = job.WindowStart!.Value; at < job.WindowEnd && !(now >= EmptyFrom && now < EmptyTo); at += TimeSpan.FromMinutes(5))
            {
                if (at.Minute % 10 != 0 || at + late > now)
                    continue;

                records++;
                missing += _stored.Add(at) ? 1 : 0;
            }

            return Task.FromResult(new JobPage(null, records) { Missing = missing, Outdated = 0 });
        });
    }

    private static PlannedJob LookJob(string owner) =>
        Planned(owner, key: $"{SecondLook.KeyPrefix}2026-03-10T00:00:00Z/2026-03-10T00:00:00Z", mode: JobMode.Manual,
            priority: Priorities.Of(JobPriority.Low, 0), windowStart: Noon.AddDays(-2), windowEnd: Noon.AddHours(-12));

    /// <summary>Plans every hour and runs what is due, as an application does.</summary>
    private async Task LiveUntilAsync(DateTimeOffset until, ScriptedHandler? handler = null, TimeSpan? slice = null, TimeSpan? step = null, TimeSpan? overlap = null, JobOwner[]? owners = null)
    {
        var scripted = handler ?? new ScriptedHandler((_, _) => Task.FromResult(new JobPage(null, 10)));
        var queue = Orders(every: Hour, slice: slice, overlap: overlap);
        while (_clock.GetUtcNow() < until)
        {
            await new QueuePlanner(Store, _clock).PlanAsync(queue, owners ?? [Owner], CancellationToken.None);
            while (await LeaseAsync(Worker, _clock.GetUtcNow()) is { } job)
                await Runner(scripted, _clock).RunAsync(queue, job, Worker, CancellationToken.None);

            _clock.Advance(step ?? Hour);
        }
    }

    private async Task<IReadOnlyList<Job>> LooksAsync() => [.. (await JobsAsync()).Where(job => job.IsVerification && !HistoryScan.IsKey(job.DedupKey!))];

    private Task<string?> FoundAsync() => ScalarAsync<string>(
        $"SELECT records || ' records, ' || coalesce(missing::text, 'unknown') || ' missing, ' || coalesce(outdated::text, 'unknown') || ' outdated' FROM {Schema}.looks");

    private JobRunner Runner(ScriptedHandler handler, TimeProvider time)
    {
        var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
        return new JobRunner(Store, new RunningJobs(), services.GetRequiredService<IServiceScopeFactory>(), time, new SyncLaneMetrics(), _logs.For<JobRunner>());
    }

    internal static QueueOptions Orders(bool ordered = false, TimeSpan? every = null, TimeSpan? slice = null, TimeSpan? overlap = null) =>
        new SyncLaneOptions().AddQueue(Queue, queue =>
        {
            queue.Ordered = ordered;
            queue.Windowed<ScriptedHandler>("orders", TimeSpan.FromDays(7), slice ?? TimeSpan.FromDays(7), every, overlap ?? TimeSpan.FromMinutes(5), verify: true);
        }).Queue(Queue);

    /// <summary>A clock whose measured time moves with it, for pages that take a while.</summary>
    private sealed class Pages(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public void Advance(TimeSpan by) => _now += by;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _now.UtcTicks;
    }
}
