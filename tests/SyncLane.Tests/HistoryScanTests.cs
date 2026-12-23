using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SyncLane.Planning;
using SyncLane.Running;
using SyncLane.Storage;
using SyncLane.Telemetry;
using SyncLane.Tests.Support;

namespace SyncLane.Tests;

/// <summary>The scan of an owner's whole history that a windowed type with <c>verify</c> takes beside its daily looks.</summary>
public class HistoryScanTests : PostgresTest
{
    private const string Worker = "w";
    private static readonly DateTimeOffset Day = new(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Oldest = Day.AddDays(-60);
    private static readonly JobOwner Owner = new("store-1");
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private readonly ManualClock _clock = new(Day.AddHours(9));
    private readonly LogLines _logs = new();

    [PostgresFact]
    public async Task A_scan_finds_what_history_missed_and_says_so_once()
    {
        // While history loads, the list leaves out two days of it. No daily look reaches back that far.
        var api = new List(_clock) { Hidden = (Day.AddDays(-40), Day.AddDays(-38)), HiddenUntil = Day.AddHours(12) };
        await LiveUntilAsync(Day.AddDays(1), api);
        Assert.Equal(48, api.Lacking);

        await LiveUntilAsync(Day.AddDays(5), api);

        Assert.Equal(0, api.Lacking);
        Assert.Equal("48 missing, 0 outdated, ended", await ScanAsync());
        Assert.Single(_logs.Lines, line => line.Level == LogLevel.Warning && line.Text.Contains("48 were missing", StringComparison.Ordinal));

        // Nor is it counted for the days that were looked at: it says nothing about the overlap.
        Assert.Equal(0, await ScalarAsync<long>($"SELECT coalesce(sum(missing), 0)::bigint FROM {Schema}.job_stats"));
    }

    [PostgresFact]
    public async Task A_scan_reads_everything_once_oldest_first_and_the_next_begins_a_week_later()
    {
        var api = new List(_clock);
        await LiveUntilAsync(Day.AddDays(7), api);

        var scan = await ScansAsync();
        Assert.Equal(Oldest, scan[0].WindowStart);
        Assert.All(scan.Zip(scan.Skip(1)), pair => Assert.Equal(pair.First.WindowEnd, pair.Second.WindowStart));
        Assert.All(scan, job => Assert.Equal((JobStatus.Completed, "verify", JobPriority.Low), (job.Status, job.RequestedBy, job.PriorityLevel)));
        Assert.Single(scan.Select(job => HistoryScan.BeganAt(job.DedupKey!)).Distinct());

        await LiveUntilAsync(Day.AddDays(10), api);
        Assert.Equal(2, (await ScansAsync()).Select(job => HistoryScan.BeganAt(job.DedupKey!)).Distinct().Count());
    }

    /// <summary>A day per job would be sixty requests here, and seven hundred for two years of a shop with an order a day.</summary>
    [PostgresTheory]
    [InlineData(1, 4)]
    [InlineData(2_000, 60)]
    public async Task Jobs_grow_where_there_is_little_to_read_and_stay_a_slice_where_there_is_much(int aDay, int jobs)
    {
        var handler = new ScriptedHandler((job, _) => Task.FromResult(new JobPage(null, (int)((job.WindowEnd - job.WindowStart)!.Value.TotalDays * aDay)) { Missing = 0, Outdated = 0 }));

        await LiveUntilAsync(Day.AddDays(20), handler);

        var first = (await ScansAsync()).GroupBy(job => HistoryScan.BeganAt(job.DedupKey!)).OrderBy(scan => scan.Key).First().ToList();
        Assert.InRange(first.Count, jobs, jobs + 2);
        if (aDay > 1_000)
            Assert.All(first, job => Assert.True(job.WindowEnd - job.WindowStart <= TimeSpan.FromDays(1)));
    }

    [PostgresFact]
    public async Task A_handler_that_cannot_tell_what_is_missing_gets_no_scan()
    {
        // An empty day does not make it one that can.
        await LiveUntilAsync(Day.AddDays(5), new ScriptedHandler((_, _) => Task.FromResult(new JobPage(null, _clock.GetUtcNow().Day == Day.Day + 3 ? 0 : 10))));

        Assert.Empty(await ScansAsync());
    }

    [PostgresFact]
    public async Task History_that_was_marked_as_loaded_elsewhere_is_left_out()
    {
        var options = new SyncLaneOptions();
        Declare(options);
        var client = new SyncLaneClient(options, Store, new QueuePlanner(Store, _clock), _clock);
        (await client.MarkLoadedAsync(Queue, [new LoadedRange { Owner = Owner, Type = "orders", Start = Oldest, End = Day.AddDays(-20) }])).GetValueOrThrow();

        await LiveUntilAsync(Day.AddDays(4), new List(_clock));

        var scan = await ScansAsync();
        Assert.NotEmpty(scan);
        Assert.Equal(Day.AddDays(-20), scan.Min(job => job.WindowStart));
    }

    [PostgresFact]
    public async Task A_job_that_was_given_up_is_followed_by_shorter_ones_and_stops_neither_looks_nor_the_scan()
    {
        var api = new List(_clock);
        var given = 0;
        var tooLong = new ScriptedHandler((job, token) => HistoryScan.IsKey(job.DedupKey ?? "") && job.WindowEnd - job.WindowStart > TimeSpan.FromDays(3)
            ? throw new JobAbandonedException($"too long {++given}")
            : api.Handler.RunPageAsync(job, token));

        await LiveUntilAsync(Day.AddDays(16), tooLong);

        Assert.True(given > 0);
        var read = (await ScansAsync()).Where(job => job.Status == JobStatus.Completed).GroupBy(job => HistoryScan.BeganAt(job.DedupKey!)).OrderBy(scan => scan.Key).First().ToList();
        Assert.All(read.Zip(read.Skip(1)), pair => Assert.Equal(pair.First.WindowEnd, pair.Second.WindowStart));
        Assert.True(read[^1].WindowEnd > Day);
        Assert.Equal(Day.AddDays(15).UtcDateTime, await ScalarAsync<DateTime>($"SELECT looked_to FROM {Schema}.looks"));
    }

    [PostgresFact]
    public async Task A_job_left_over_from_an_earlier_scan_adds_nothing_to_the_next()
    {
        var api = new List(_clock);
        await LiveUntilAsync(Day.AddDays(3), api);
        var leftover = (await ScansAsync())[0];
        await LiveUntilAsync(Day.AddDays(10), api);
        var before = await StateAsync();
        Assert.DoesNotContain(HistoryScan.BeganAt(leftover.DedupKey!).ToString("yyyy-MM-dd HH", null), before, StringComparison.Ordinal);

        await ExecuteAsync($"UPDATE {Schema}.jobs SET status = 'pending', completed_at = NULL WHERE id = {leftover.Id}");
        var job = (await LeaseAsync(Worker, _clock.GetUtcNow()))!;
        await Runner(api.Handler).RunAsync(Declare(new SyncLaneOptions()), job, Worker, CancellationToken.None);

        Assert.Equal((leftover.Id, JobStatus.Completed), (job.Id, (await JobAsync(leftover.Id)).Status));
        Assert.Equal(before, await StateAsync());

        async Task<string> StateAsync() => (await ScalarAsync<string>(
            $"SELECT concat_ws('|', to_char(scan_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24'), scanned_to, scan_step, scan_pages, scan_records) FROM {Schema}.looks"))!;
    }

    /// <summary>A scan can be stuck for weeks on something a day's look never meets, and the other way round.</summary>
    [PostgresTheory]
    [InlineData("deferred", true, false)]
    [InlineData("abandoned", false, true)]
    public async Task A_stuck_job_of_a_scan_is_not_taken_for_one_of_a_look_nor_the_reverse(string status, bool outstanding, bool givenUp)
    {
        await LiveUntilAsync(Day.AddDays(3), new List(_clock));

        Assert.Equal(((false, false), (outstanding, givenUp)), await StuckAsync(HistoryScan.KeyPrefix));
        Assert.Equal(((outstanding, givenUp), (false, false)), await StuckAsync(SecondLook.KeyPrefix + "2"));

        async Task<((bool, bool) Look, (bool, bool) Scan)> StuckAsync(string prefix)
        {
            await ExecuteAsync($"UPDATE {Schema}.jobs SET status = 'completed' WHERE mode = 'manual'");
            await ExecuteAsync($"UPDATE {Schema}.jobs SET status = '{status}' WHERE id = (SELECT max(id) FROM {Schema}.jobs WHERE starts_with(dedup_key, '{prefix}'))");
            var look = (await Store.GetCoverageAsync(Queue, [Owner], _clock.GetUtcNow(), CancellationToken.None))[new CoverageKey(Owner.Key, "orders")].Look!;
            return ((look.Outstanding, look.GivenUp), (look.Scan!.Outstanding, look.Scan.GivenUp));
        }
    }

    private Task<string?> ScanAsync() => ScalarAsync<string>(
        $"SELECT scan_missing || ' missing, ' || scan_outdated || ' outdated, ' || CASE WHEN scanned_to >= scan_to THEN 'ended' ELSE 'under way' END FROM {Schema}.looks");

    private async Task<IReadOnlyList<Job>> ScansAsync() => [.. (await JobsAsync()).Where(job => HistoryScan.IsKey(job.DedupKey!)).OrderBy(job => job.WindowStart).ThenBy(job => job.Id)];

    private Task LiveUntilAsync(DateTimeOffset until, List api) => LiveUntilAsync(until, api.Handler);

    /// <summary>Plans every hour and runs what is due, as an application does.</summary>
    private async Task LiveUntilAsync(DateTimeOffset until, ScriptedHandler handler)
    {
        var queue = Declare(new SyncLaneOptions());
        while (_clock.GetUtcNow() < until)
        {
            await new QueuePlanner(Store, _clock).PlanAsync(queue, [Owner], CancellationToken.None);
            while (await LeaseAsync(Worker, _clock.GetUtcNow()) is { } job)
                await Runner(handler).RunAsync(queue, job, Worker, CancellationToken.None);

            _clock.Advance(Hour);
        }
    }

    private static QueueOptions Declare(SyncLaneOptions options) => options.AddQueue(Queue, queue =>
        queue.Windowed<ScriptedHandler>("orders", TimeSpan.FromDays(60), TimeSpan.FromDays(1), Hour, TimeSpan.FromMinutes(5), verify: true)).Queue(Queue);

    private JobRunner Runner(ScriptedHandler handler)
    {
        var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
        return new JobRunner(Store, new RunningJobs(), services.GetRequiredService<IServiceScopeFactory>(), _clock, new SyncLaneMetrics(), _logs.For<JobRunner>());
    }

    /// <summary>A list with a change every hour for sixty days, and the table its records go to.</summary>
    private sealed class List(ManualClock clock)
    {
        private readonly HashSet<DateTimeOffset> _stored = [];

        public (DateTimeOffset From, DateTimeOffset To) Hidden { get; init; }

        public DateTimeOffset HiddenUntil { get; init; }

        /// <summary>Changes of the history that are not in the table.</summary>
        public int Lacking => Enumerable.Range(0, 60 * 24).Count(n => !_stored.Contains(Oldest + n * Hour));

        public ScriptedHandler Handler => new((job, _) =>
        {
            var (records, missing) = (0, 0);
            for (var at = Whole(job.WindowStart!.Value); at < job.WindowEnd; at += Hour)
            {
                if (clock.GetUtcNow() < HiddenUntil && at >= Hidden.From && at < Hidden.To)
                    continue;

                records++;
                missing += _stored.Add(at) ? 1 : 0;
            }

            return Task.FromResult(new JobPage(null, records) { Missing = missing, Outdated = 0 });
        });

        private static DateTimeOffset Whole(DateTimeOffset start) => start.Ticks % Hour.Ticks == 0 ? start : Slots.Period(start + Hour, Hour, TimeSpan.Zero);
    }
}
