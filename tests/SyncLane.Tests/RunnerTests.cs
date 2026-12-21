using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SyncLane.Running;
using SyncLane.Telemetry;
using SyncLane.Tests.Support;

namespace SyncLane.Tests;

public class RunnerTests : PostgresTest
{
    private const string Worker = "w";

    private readonly ManualClock _clock = new(Noon);

    [PostgresFact]
    public async Task A_job_runs_page_by_page_until_there_is_no_next_cursor()
    {
        var handler = new ScriptedHandler((job, _) => Task.FromResult(job.Cursor switch
        {
            null => new JobPage("2", 100),
            "2" => new JobPage("3", 100),
            _ => new JobPage(null, 40)
        }));

        var job = await RunAsync(handler);

        Assert.Equal([null, "2", "3"], handler.Cursors);
        Assert.Equal((JobStatus.Completed, 240L, 1), (job.Status, job.ProcessedCount, job.AttemptCount));
        Assert.Null(job.Cursor);
        Assert.Null(job.Error);
    }

    [PostgresFact]
    public async Task A_postponed_job_gives_its_slot_back_without_using_an_attempt_and_continues_from_its_cursor()
    {
        var postponements = 1;
        var handler = new ScriptedHandler((job, _) => job.Cursor switch
        {
            null => Task.FromResult(new JobPage("2", 100)),
            "2" when postponements-- > 0 => throw new JobPostponedException("Waiting for a budget.", TimeSpan.FromMinutes(10)),
            _ => Task.FromResult(new JobPage(null, 40))
        });

        var postponed = await RunAsync(handler);
        var tooEarly = await LeaseAsync(Worker, _clock.GetUtcNow().AddMinutes(9));
        _clock.Advance(TimeSpan.FromMinutes(10));
        var completed = await RunAsync(handler, enqueue: false);

        Assert.Equal((JobStatus.Pending, "2", 100L, 0), (postponed.Status, postponed.Cursor, postponed.ProcessedCount, postponed.AttemptCount));
        Assert.Equal(Noon.AddMinutes(10), postponed.NextRunAt);
        Assert.Equal("JobPostponedException: Waiting for a budget.", postponed.Error);
        Assert.Null(tooEarly);
        Assert.Equal((JobStatus.Completed, 140L, 1), (completed.Status, completed.ProcessedCount, completed.AttemptCount));
    }

    [PostgresFact]
    public async Task A_failed_job_runs_again_from_the_page_it_stopped_at()
    {
        var failures = 1;
        var handler = new ScriptedHandler((job, _) => job.Cursor switch
        {
            null => Task.FromResult(new JobPage("2", 100)),
            "2" when failures-- > 0 => throw new TimeoutException("No answer in 30 s."),
            "2" => Task.FromResult(new JobPage("3", 100)),
            _ => Task.FromResult(new JobPage(null, 40))
        });

        var failed = await RunAsync(handler);
        _clock.Advance(TimeSpan.FromMinutes(1));
        var completed = await RunAsync(handler);

        Assert.Equal((JobStatus.Failed, "2", 100L, 1), (failed.Status, failed.Cursor, failed.ProcessedCount, failed.AttemptCount));
        Assert.Equal("TimeoutException: No answer in 30 s.", failed.Error);
        // Fifteen seconds, and up to a fifth more for this job.
        Assert.InRange(failed.NextRunAt, Noon.AddSeconds(15), Noon.AddSeconds(18));
        Assert.Equal([null, "2", "2", "3"], handler.Cursors);
        // The second run saved pages, so it is the job's first attempt since its last progress.
        Assert.Equal((JobStatus.Completed, 240L, 1), (completed.Status, completed.ProcessedCount, completed.AttemptCount));
        Assert.Null(completed.Error);
    }

    [PostgresFact]
    public async Task A_job_that_saves_pages_between_failures_is_never_abandoned_for_failures_spread_over_its_life()
    {
        // Every page after the first fails once, then works: three failures in all, with two attempts allowed.
        var failed = new HashSet<string>();
        var handler = new ScriptedHandler((job, _) => job.Cursor switch
        {
            null => Task.FromResult(new JobPage("2", 10)),
            { } cursor when failed.Add(cursor) => throw new TimeoutException("No answer in 30 s."),
            "2" => Task.FromResult(new JobPage("3", 10)),
            "3" => Task.FromResult(new JobPage("4", 10)),
            _ => Task.FromResult(new JobPage(null, 10))
        });
        var queue = Options<ScriptedHandler>(options => options.MaxAttempts = 2);

        var runs = new List<Job> { await RunAsync(handler, queue) };

        // Sequential: each run starts where the previous one stopped.
        for (var run = 0; run < 3; run++)
        {
            _clock.Advance(TimeSpan.FromHours(1));
            runs.Add(await RunAsync(handler, queue, enqueue: false));
        }

        Assert.Equal([JobStatus.Failed, JobStatus.Failed, JobStatus.Failed, JobStatus.Completed], runs.Select(job => job.Status));
        Assert.All(runs.Take(3), job => Assert.Equal(1, job.AttemptCount));
        Assert.Equal(40L, runs[^1].ProcessedCount);
    }

    [PostgresFact]
    public async Task A_job_that_keeps_failing_is_deferred_and_then_abandoned()
    {
        var handler = new ScriptedHandler((_, _) => throw new InvalidOperationException("Always broken."));
        var queue = Options<ScriptedHandler>(options => options.MaxAttempts = 2);

        var first = await RunAsync(handler, queue);
        _clock.Advance(TimeSpan.FromMinutes(1));
        var second = await RunAsync(handler, queue);
        var third = await RunAsync(handler, queue);
        var afterwards = await LeaseAsync(Worker, _clock.GetUtcNow().AddDays(1));

        Assert.Equal((JobStatus.Failed, 1), (first.Status, first.AttemptCount));
        Assert.Equal((JobStatus.Deferred, 2), (second.Status, second.AttemptCount));
        Assert.Equal((JobStatus.Abandoned, 3), (third.Status, third.AttemptCount));
        Assert.Equal(_clock.GetUtcNow(), third.CompletedAt);
        Assert.Null(afterwards);
    }

    [PostgresFact]
    public async Task A_throttled_job_waits_as_long_as_the_other_side_asked()
    {
        var handler = new ScriptedHandler((_, _) => throw new JobThrottledException("429 Too Many Requests", TimeSpan.FromSeconds(90)));

        var job = await RunAsync(handler);

        Assert.Equal((JobStatus.Failed, Noon.AddSeconds(90)), (job.Status, job.NextRunAt));
    }

    [PostgresFact]
    public async Task A_handler_can_give_a_job_up_on_the_first_attempt()
    {
        var handler = new ScriptedHandler((_, _) => throw new JobAbandonedException("Access was revoked."));

        var job = await RunAsync(handler);

        Assert.Equal((JobStatus.Abandoned, 1, "JobAbandonedException: Access was revoked."), (job.Status, job.AttemptCount, job.Error));
    }

    [PostgresFact]
    public async Task A_stopping_worker_hands_its_job_back_with_the_cursor_and_the_attempt()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = new CancellationTokenSource();
        var queue = Options<BlockingHandler>();
        await EnqueueAsync(Noon, Planned("a", key: "1"));
        var leased = await LeaseAsync(Worker, Noon);

        var running = Runner(new BlockingHandler(started)).RunAsync(queue, leased!, Worker, stopping.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stopping.CancelAsync();
        await running;

        var job = await JobAsync(leased!.Id);
        Assert.Equal((JobStatus.Pending, BlockingHandler.SecondPage, 10L, 0), (job.Status, job.Cursor, job.ProcessedCount, job.AttemptCount));
        Assert.Null(job.LeasedBy);
    }

    [PostgresFact]
    public async Task A_job_without_a_handler_is_abandoned_with_a_reason()
    {
        await EnqueueAsync(Noon, Planned("a", "forgotten", key: "1"));
        var leased = await LeaseAsync(Worker, Noon);

        await Runner(new ScriptedHandler((_, _) => throw new InvalidOperationException("Must not run."))).RunAsync(Options<ScriptedHandler>(), leased!, Worker, CancellationToken.None);

        var job = await JobAsync(leased!.Id);
        Assert.Equal(JobStatus.Abandoned, job.Status);
        Assert.Contains("No handler is declared for job type 'forgotten'", job.Error);
    }

    [PostgresFact]
    public async Task A_job_that_gets_an_answer_again_after_failing_wakes_the_jobs_of_its_queue_that_failed_before_it()
    {
        await EnqueueAsync(Noon, Planned("a", key: "1"), Planned("b", key: "1"), Planned("c", key: "1"), Planned("d", key: "1"));
        await InsertRowAsync("e", JobMode.Initial, JobStatus.Failed, Noon.AddMinutes(-5), queue: "other");
        await FailedAsync("a", due: Noon.AddSeconds(-1), at: Noon.AddMinutes(-1));
        await FailedAsync("b", due: Noon.AddMinutes(2), at: Noon.AddMinutes(-1));
        await FailedAsync("c", due: Noon.AddMinutes(2), at: Noon.AddMinutes(-1));
        await FailedAsync("d", due: Noon.AddMinutes(2), at: Noon.AddMinutes(-1), status: "deferred");
        await ExecuteAsync($"UPDATE {Schema}.jobs SET next_run_at = '{Noon.AddMinutes(2):O}', updated_at = '{Noon.AddMinutes(-1):O}' WHERE queue = 'other'");

        var recovered = await RunAsync(new ScriptedHandler((_, _) => Task.FromResult(new JobPage(null, 1))), enqueue: false);

        var jobs = (await JobsAsync()).ToDictionary(job => job.Owner);
        Assert.Equal(JobStatus.Completed, recovered.Status);
        Assert.Equal((JobStatus.Pending, Noon, 1), (jobs["b"].Status, jobs["b"].NextRunAt, jobs["b"].AttemptCount));
        Assert.Equal((JobStatus.Pending, Noon), (jobs["c"].Status, jobs["c"].NextRunAt));
        Assert.Equal((JobStatus.Deferred, Noon.AddMinutes(2)), (jobs["d"].Status, jobs["d"].NextRunAt));
        Assert.Equal("failed", await ScalarAsync<string>($"SELECT status FROM {Schema}.jobs WHERE queue = 'other'"));
    }

    [PostgresFact]
    public async Task A_job_that_succeeds_at_its_first_attempt_wakes_no_one()
    {
        await EnqueueAsync(Noon, Planned("a", key: "1"), Planned("b", key: "1"));
        await FailedAsync("b", due: Noon.AddMinutes(2), at: Noon.AddMinutes(-1));

        await RunAsync(new ScriptedHandler((_, _) => Task.FromResult(new JobPage(null, 1))), enqueue: false);

        var waiting = (await JobsAsync()).Single(job => job.Owner == "b");
        Assert.Equal((JobStatus.Failed, Noon.AddMinutes(2)), (waiting.Status, waiting.NextRunAt));
    }

    [PostgresFact]
    public async Task A_job_that_failed_after_the_recovering_attempt_began_is_not_woken_by_it()
    {
        await EnqueueAsync(Noon, Planned("a", key: "1"), Planned("b", key: "1"));
        await FailedAsync("a", due: Noon.AddSeconds(-1), at: Noon.AddMinutes(-1));
        await FailedAsync("b", due: Noon.AddMinutes(2), at: Noon.AddSeconds(1));

        await RunAsync(new ScriptedHandler((_, _) => Task.FromResult(new JobPage(null, 1))), enqueue: false);

        var waiting = (await JobsAsync()).Single(job => job.Owner == "b");
        Assert.Equal((JobStatus.Failed, Noon.AddMinutes(2)), (waiting.Status, waiting.NextRunAt));
    }

    [PostgresFact]
    public async Task A_job_that_keeps_taking_its_worker_down_is_abandoned_instead_of_running_forever()
    {
        var handler = new ScriptedHandler((_, _) => Task.FromResult(new JobPage(null, 1)));
        await EnqueueAsync(Noon, Planned("a", key: "1"));
        // Seventeen regular attempts and the deferred one were all taken, and the worker went down each time.
        await ExecuteAsync($"UPDATE {Schema}.jobs SET attempt_count = 18");

        var job = await RunAsync(handler, enqueue: false);

        Assert.Empty(handler.Cursors);
        Assert.Equal((JobStatus.Abandoned, 19), (job.Status, job.AttemptCount));
    }

    [PostgresFact]
    public async Task A_worker_that_lost_its_job_stops_without_touching_it()
    {
        var handler = new ScriptedHandler(async (_, _) =>
        {
            await ExecuteAsync($"UPDATE {Schema}.jobs SET leased_by = 'someone-else'");
            return new JobPage("2", 100);
        });

        var job = await RunAsync(handler);

        Assert.Single(handler.Cursors);
        Assert.Equal((JobStatus.Running, "someone-else", 0L), (job.Status, job.LeasedBy, job.ProcessedCount));
        Assert.Null(job.Cursor);
    }

    [PostgresFact]
    public async Task The_lease_is_renewed_while_a_long_page_runs()
    {
        var lease = TimeSpan.FromSeconds(2);
        var handler = new ScriptedHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            return new JobPage(null, 1);
        });
        var queue = Options<ScriptedHandler>(options => options.LeaseDuration = lease);
        var start = DateTimeOffset.UtcNow;
        await EnqueueAsync(start, Planned("a", key: "1"));
        var leased = await Store.LeaseAsync(Queue, Worker, start, start + lease, CancellationToken.None);

        var running = Runner(handler, TimeProvider.System).RunAsync(queue, leased!, Worker, CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        var takenOver = await LeaseAsync("other", DateTimeOffset.UtcNow, lease);
        await running;

        Assert.Null(takenOver);
        Assert.Equal(JobStatus.Completed, (await JobAsync(leased!.Id)).Status);
    }

    [PostgresFact]
    public async Task A_handler_that_wakes_after_its_job_was_taken_over_and_moved_on_changes_nothing()
    {
        var awake = new TaskCompletionSource();
        var handler = new ScriptedHandler(async (_, _) =>
        {
            await awake.Task;
            return new JobPage(null, 40);
        });
        await EnqueueAsync(Noon, Planned("a", key: "1"));
        var leased = (await LeaseAsync(Worker, Noon))!;

        // The clock stands still, so the paused worker renews nothing; the job is taken over by a worker of the same
        // name, as a second container with the same hostname would, and moved on before the first one wakes.
        var running = Runner(handler).RunAsync(Options<ScriptedHandler>(), leased, Worker, CancellationToken.None);
        var later = Noon.AddMinutes(6);
        var takenOver = (await LeaseAsync(Worker, later))!;
        await Store.CheckpointAsync(takenOver, "page-3", 80, later, later.AddMinutes(5), CancellationToken.None);
        awake.SetResult();
        await running;

        var job = await JobAsync(leased.Id);
        Assert.Single(handler.Cursors);
        Assert.Equal(("page-3", 80L, JobStatus.Running), (job.Cursor, job.ProcessedCount, job.Status));
    }

    [PostgresFact]
    public async Task Every_page_gets_a_handler_from_a_scope_of_its_own()
    {
        var log = new ScopeLog();
        var services = new ServiceCollection().AddSingleton(log).AddScoped<ScopedHandler>().BuildServiceProvider();
        var runner = new JobRunner(Store, new RunningJobs(), services.GetRequiredService<IServiceScopeFactory>(), _clock, new SyncLaneMetrics(), NullLogger<JobRunner>.Instance);
        await EnqueueAsync(Noon, Planned("a", key: "1"));
        var leased = await LeaseAsync(Worker, Noon);

        await runner.RunAsync(Options<ScopedHandler>(), leased!, Worker, CancellationToken.None);

        Assert.Equal(3, log.Instances.Distinct().Count());
        Assert.Equal(JobStatus.Completed, (await JobAsync(leased!.Id)).Status);
    }

    [PostgresFact]
    public async Task The_pages_an_attempt_finished_are_counted_with_the_time_they_took_also_when_it_fails_later()
    {
        var clock = new Stopwatch();
        var failures = 1;
        var handler = new ScriptedHandler((job, _) =>
        {
            clock.Now += TimeSpan.FromSeconds(job.Cursor is null ? 2 : 5);
            return job.Cursor switch
            {
                null => Task.FromResult(new JobPage("2", 100)),
                "2" when failures-- > 0 => throw new TimeoutException("No answer in 30 s."),
                _ => Task.FromResult(new JobPage(null, 40))
            };
        });
        await EnqueueAsync(Noon, Planned("a", key: "1"));

        await Runner(handler, clock).RunAsync(Options<ScriptedHandler>(), (await LeaseAsync(Worker, Noon))!, Worker, CancellationToken.None);
        var afterFailure = await CountedAsync();
        await Runner(handler, clock).RunAsync(Options<ScriptedHandler>(), (await LeaseAsync(Worker, Noon.AddMinutes(10)))!, Worker, CancellationToken.None);

        Assert.Equal("1 pages, 2000 ms", afterFailure);
        Assert.Equal("2 pages, 7000 ms", await CountedAsync());

        Task<string?> CountedAsync() => ScalarAsync<string>($"SELECT sum(pages) || ' pages, ' || sum(page_ms) || ' ms' FROM {Schema}.job_stats");
    }

    private Task<int> FailedAsync(string owner, DateTimeOffset due, DateTimeOffset at, string status = "failed") =>
        ExecuteAsync($"UPDATE {Schema}.jobs SET status = '{status}', attempt_count = 1, error = 'TimeoutException: slow', " +
                     $"next_run_at = '{due:O}', updated_at = '{at:O}' WHERE queue = '{Queue}' AND owner = '{owner}'");

    private async Task<Job> RunAsync(ScriptedHandler handler, QueueOptions? queue = null, bool enqueue = true)
    {
        if (enqueue)
            await EnqueueAsync(Noon, Planned("a", key: "1"));

        var leased = await LeaseAsync(Worker, _clock.GetUtcNow())
            ?? throw new InvalidOperationException("No job is due.");

        await Runner(handler).RunAsync(queue ?? Options<ScriptedHandler>(), leased, Worker, CancellationToken.None);
        return await JobAsync(leased.Id);
    }

    private JobRunner Runner<THandler>(THandler handler, TimeProvider? time = null) where THandler : class, IJobHandler
    {
        var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
        return new JobRunner(Store, new RunningJobs(), services.GetRequiredService<IServiceScopeFactory>(), time ?? _clock, new SyncLaneMetrics(), NullLogger<JobRunner>.Instance);
    }

    /// <summary>Stands at noon, and measures the time the test says has passed.</summary>
    private sealed class Stopwatch : TimeProvider
    {
        public TimeSpan Now { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => Noon;

        public override long GetTimestamp() => Now.Ticks;
    }

    private static QueueOptions Options<THandler>(Action<QueueOptions>? tune = null) where THandler : class, IJobHandler =>
        new SyncLaneOptions()
            .AddQueue(Queue, options =>
            {
                options.Snapshot<THandler>("orders");
                tune?.Invoke(options);
            })
            .Queue(Queue);
}
