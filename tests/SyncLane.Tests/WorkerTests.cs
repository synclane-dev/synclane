using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SyncLane.Tests.Support;

namespace SyncLane.Tests;

public class WorkerTests : PostgresTest
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    [PostgresFact]
    public async Task The_host_plans_and_runs_everything_and_keeps_each_lane_to_one_job_at_a_time()
    {
        var probe = new LaneProbe();
        JobOwner[] owners =
        [
            new("store-1", "seller-a"), new("store-2", "seller-a"),
            new("store-3", "seller-b"), new("store-4", "seller-b"),
            new("store-5"), new("store-6")
        ];

        using var host = Host(
            services => services.AddSingleton(probe).AddSingleton(new FixedOwners(owners)),
            queue =>
            {
                queue.Concurrency = 4;
                queue.Owners<FixedOwners>();
                queue.Snapshot<ProbeHandler>("products");
                queue.Windowed<ProbeHandler>("orders", TimeSpan.FromDays(90), TimeSpan.FromDays(30));
            });

        await host.StartAsync();
        var jobs = await WaitAsync(all => all.Count == 24 && all.All(job => job.Status == JobStatus.Completed));
        var progress = await host.Services.GetRequiredService<ISyncLane>().GetProgressAsync(Queue, "store-1");
        await host.StopAsync();

        Assert.Equal(1, probe.MostPerLane);
        Assert.InRange(probe.MostOverall, 2, 4);
        Assert.All(jobs, job => Assert.Equal((10L, 1), (job.ProcessedCount, job.AttemptCount)));
        Assert.Equal(new OwnerProgress(4, 4, 0, 0), progress.Value);
        Assert.True(progress.GetValueOrThrow().IsComplete);
    }

    [PostgresFact]
    public async Task Slices_of_one_owner_run_at_once_up_to_what_the_type_allows()
    {
        var probe = new LaneProbe();
        using var host = Host(
            services => services.AddSingleton(probe).AddSingleton(new FixedOwners([new("store-1")])),
            queue =>
            {
                queue.Concurrency = 6;
                queue.Owners<FixedOwners>();
                queue.Windowed<ProbeHandler>("orders", TimeSpan.FromDays(720), TimeSpan.FromDays(30), parallel: 3);
            });

        await host.StartAsync();
        await WaitAsync(all => all.Count == 24 && all.All(job => job.Status == JobStatus.Completed));
        var progress = await host.Services.GetRequiredService<ISyncLane>().GetProgressAsync(Queue, "store-1");
        await host.StopAsync();

        Assert.Equal(1, probe.MostPerLane);
        Assert.InRange(probe.MostOverall, 2, 3);
        Assert.Equal(new OwnerProgress(24, 24, 0, 0), progress.Value);
    }

    [PostgresFact]
    public async Task A_job_created_before_the_process_listens_does_not_wait_for_the_poll()
    {
        using var host = Host(
            services => services.AddSingleton(new Calls()),
            queue => queue.Handle<OnePageHandler>("orders"),
            poll: TimeSpan.FromMinutes(10));
        var feed = host.Services.GetRequiredService<Monitoring.JobChangeFeed>();
        await host.StartAsync();
        await feed.ListeningAsync(CancellationToken.None).WaitAsync(Patience);

        feed.SetListening(false);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        await host.Services.GetRequiredService<ISyncLane>()
            .EnqueueAsync(new NewJob { Queue = Queue, Owner = new JobOwner("store-1"), Type = "orders" });
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        var unheard = Assert.Single(await JobsAsync()).Status;
        feed.SetListening(true);

        await WaitAsync(all => all.All(job => job.Status == JobStatus.Completed));
        await host.StopAsync();
        Assert.Equal(JobStatus.Pending, unheard);
    }

    [PostgresFact]
    public async Task Stopping_the_host_hands_running_jobs_back_so_the_next_start_continues_them()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var host = Host(
            services => services.AddSingleton(started),
            queue => queue.Handle<BlockingHandler>("orders"));

        await host.StartAsync();
        var enqueued = await host.Services.GetRequiredService<ISyncLane>()
            .EnqueueAsync(new NewJob { Queue = Queue, Owner = new JobOwner("store-1"), Type = "orders" });
        await started.Task.WaitAsync(Patience);
        await host.StopAsync();

        var job = Assert.Single(await JobsAsync());
        Assert.True(enqueued.Succeeded);
        Assert.Equal(job.Id, enqueued.Value);
        Assert.Equal((JobMode.Manual, JobStatus.Pending, BlockingHandler.SecondPage, 0), (job.Mode, job.Status, job.Cursor, job.AttemptCount));
    }

    [PostgresFact]
    public async Task A_job_whose_end_could_not_be_written_runs_again_as_soon_as_the_database_answers()
    {
        var lines = new LogLines();
        var calls = new Calls();
        await RefuseEndsAsync();

        using var host = Host(
            services => services.AddSingleton<ILoggerProvider>(lines).AddSingleton(calls),
            queue =>
            {
                queue.LeaseDuration = TimeSpan.FromMinutes(10);
                queue.Handle<OnePageHandler>("orders");
            });

        await host.StartAsync();
        await host.Services.GetRequiredService<ISyncLane>()
            .EnqueueAsync(new NewJob { Queue = Queue, Owner = new JobOwner("store-1"), Type = "orders" });
        await lines.WaitForAsync(LogLevel.Error, "could not take or finish a job", Patience);
        await ExecuteAsync($"DELETE FROM {Schema}.refuse_ends");

        var jobs = await WaitAsync(all => all.Single().Status == JobStatus.Completed);
        await host.StopAsync();

        Assert.Equal(2, calls.Count);
        await lines.WaitForAsync(LogLevel.Information, "handed back 1 job(s) it could not finish recording", Patience);
        Assert.Single(jobs);
    }

    [PostgresFact]
    public async Task A_stopping_worker_hands_back_the_job_whose_end_it_could_not_write()
    {
        var lines = new LogLines();
        await RefuseEndsAsync();

        using var host = Host(
            services => services.AddSingleton<ILoggerProvider>(lines).AddSingleton(new Calls()),
            queue =>
            {
                queue.LeaseDuration = TimeSpan.FromMinutes(10);
                queue.Handle<OnePageHandler>("orders");
            },
            poll: TimeSpan.FromMinutes(10));

        // Waiting before the start, so the slot's first look finds it, with no wake-up to wait for.
        await host.Services.GetRequiredService<ISyncLane>()
            .EnqueueAsync(new NewJob { Queue = Queue, Owner = new JobOwner("store-1"), Type = "orders" });
        await host.StartAsync();
        await lines.WaitForAsync(LogLevel.Error, "could not take or finish a job", Patience);
        await ExecuteAsync($"DELETE FROM {Schema}.refuse_ends");
        await host.StopAsync();

        var job = Assert.Single(await JobsAsync());
        Assert.Equal((JobStatus.Pending, (string?)null, 1, (string?)null), (job.Status, job.Cursor, job.AttemptCount, job.LeasedBy));
    }

    [PostgresFact]
    public async Task A_database_outage_is_logged_once_as_it_starts_and_once_as_it_ends()
    {
        var lines = new LogLines();
        await RefuseEndsAsync();

        using var host = Host(
            services => services.AddSingleton<ILoggerProvider>(lines).AddSingleton(new Calls()),
            queue =>
            {
                queue.LeaseDuration = TimeSpan.FromMinutes(10);
                queue.Handle<OnePageHandler>("orders");
            });

        await host.StartAsync();
        await host.Services.GetRequiredService<ISyncLane>()
            .EnqueueAsync(new NewJob { Queue = Queue, Owner = new JobOwner("store-1"), Type = "orders" });
        await lines.WaitForAsync(LogLevel.Debug, "still could not take or finish a job", Patience);
        await ExecuteAsync($"DELETE FROM {Schema}.refuse_ends");
        await lines.WaitForAsync(LogLevel.Information, "takes jobs again, after", Patience);
        await WaitAsync(all => all.Single().Status == JobStatus.Completed);
        await host.StopAsync();

        var failures = lines.Lines.Where(line => line.Text.Contains("could not take or finish a job", StringComparison.Ordinal)).ToList();
        Assert.Equal(1, failures.Count(line => line.Level == LogLevel.Error));
        Assert.Contains(failures, line => line.Level == LogLevel.Debug);
        Assert.Single(lines.Lines, line => line.Text.Contains("takes jobs again", StringComparison.Ordinal));
    }

    /// <summary>
    /// Makes the database refuse every write that ends a running job, as a database that went away between the last page
    /// and the end of the attempt does, until the row in <c>refuse_ends</c> is deleted.
    /// </summary>
    private Task<int> RefuseEndsAsync() => ExecuteAsync(
        $"""
        CREATE TABLE {Schema}.refuse_ends (refused boolean);
        INSERT INTO {Schema}.refuse_ends VALUES (true);
        CREATE FUNCTION {Schema}.refuse_end() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF OLD.status = 'running' AND NEW.status <> 'running' AND EXISTS (SELECT 1 FROM {Schema}.refuse_ends) THEN
                RAISE EXCEPTION 'the database is not answering';
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER refuse_end BEFORE UPDATE ON {Schema}.jobs FOR EACH ROW EXECUTE FUNCTION {Schema}.refuse_end();
        """);

    private sealed class Calls
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Add() => Interlocked.Increment(ref _count);
    }

    private sealed class OnePageHandler(Calls calls) : IJobHandler
    {
        public Task<JobPage> RunPageAsync(Job job, CancellationToken cancellationToken)
        {
            calls.Add();
            return Task.FromResult(new JobPage(null, 1));
        }
    }

    private IHost Host(Action<IServiceCollection> register, Action<QueueOptions> configure, TimeSpan? poll = null)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Debug);
        register(builder.Services);

        builder.Services.AddSyncLane(options =>
        {
            options.ConnectionString = ConnectionString!;
            options.ListenConnectionString = ListenConnectionString;
            options.Schema = Schema;
            options.PlanInterval = TimeSpan.FromMilliseconds(200);
            options.PollInterval = poll ?? TimeSpan.FromMilliseconds(50);
            options.AddQueue(Queue, configure);
        });

        return builder.Build();
    }

    private async Task<IReadOnlyList<Job>> WaitAsync(Func<IReadOnlyList<Job>, bool> done)
    {
        using var timeout = new CancellationTokenSource(Patience);

        while (true)
        {
            var jobs = await JobsAsync();
            if (done(jobs))
                return jobs;

            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }
    }
}
