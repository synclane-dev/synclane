using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SyncLane.Storage;
using SyncLane.Tests.Support;

namespace SyncLane.Tests;

public class RetentionTests : PostgresTest
{
    private static readonly DateTimeOffset Now = new(2026, 8, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);
    private static readonly TimeSpan Month = TimeSpan.FromDays(30);

    [PostgresFact]
    public async Task Only_completed_recurring_and_manual_jobs_older_than_the_setting_are_deleted()
    {
        var month = Now.AddDays(-30);
        await InsertRowAsync("a", JobMode.Initial, JobStatus.Completed, month, key: "initial", completedAt: month);
        await InsertRowAsync("a", JobMode.Recurring, JobStatus.Completed, month, key: "old", completedAt: month);
        await InsertRowAsync("a", JobMode.Manual, JobStatus.Completed, month, key: "manual", completedAt: month);
        await InsertRowAsync("a", JobMode.Recurring, JobStatus.Completed, Now.AddDays(-1), key: "recent", completedAt: Now.AddDays(-1));
        await InsertRowAsync("a", JobMode.Recurring, JobStatus.Abandoned, month, key: "given-up", completedAt: month);
        await InsertRowAsync("a", JobMode.Recurring, JobStatus.Pending, month, key: "waiting");
        await InsertRowAsync("a", JobMode.Recurring, JobStatus.Completed, month, key: "other-app", completedAt: month, queue: "another-application");

        var deleted = await Retention().CleanAsync([Queue], Week, CancellationToken.None);

        Assert.Equal(2, deleted);
        Assert.Equal(["initial", "recent", "given-up", "waiting"], (await JobsAsync()).Select(job => job.DedupKey));
        Assert.Equal(1, await ScalarAsync<long>($"SELECT count(*) FROM {Schema}.jobs WHERE queue = 'another-application'"));
    }

    [PostgresFact]
    public async Task Cleaning_goes_on_batch_after_batch_until_nothing_due_is_left()
    {
        var count = RetentionService.BatchSize * 2 + 345;
        await ExecuteAsync(
            $"""
            INSERT INTO {Schema}.jobs (queue, owner, lane, type, mode, status, dedup_key, next_run_at, created_at, completed_at, updated_at)
            SELECT '{Queue}', 'a', 'a', 'orders', 'recurring', 'completed', 'r' || n, now(), now(), '{Now.AddDays(-30):O}'::timestamptz, now()
            FROM generate_series(1, {count}) AS n
            """);

        var deleted = await Retention().CleanAsync([Queue], Week, CancellationToken.None);

        Assert.Equal(count, deleted);
        Assert.Equal(0, await ScalarAsync<long>($"SELECT count(*) FROM {Schema}.jobs"));
    }

    [PostgresFact]
    public async Task Only_manual_jobs_given_up_longer_ago_than_the_setting_are_deleted()
    {
        var old = Now.AddDays(-45);
        var recent = Now.AddDays(-3);
        await InsertRowAsync("a", JobMode.Manual, JobStatus.Abandoned, old, key: "old-delivery", completedAt: old);
        await InsertRowAsync("a", JobMode.Manual, JobStatus.Abandoned, recent, key: "recent-delivery", completedAt: recent);
        await InsertRowAsync("a", JobMode.Initial, JobStatus.Abandoned, old, key: "history-slice", completedAt: old);
        await InsertRowAsync("a", JobMode.Recurring, JobStatus.Abandoned, old, key: "period", completedAt: old);
        await InsertRowAsync("a", JobMode.Manual, JobStatus.Failed, old, key: "still-trying");
        await InsertRowAsync("a", JobMode.Manual, JobStatus.Deferred, old, key: "stepped-aside");
        await InsertRowAsync("a", JobMode.Manual, JobStatus.Pending, old, key: "waiting-for-years");
        await InsertRowAsync("a", JobMode.Manual, JobStatus.Abandoned, old, key: "other-app", completedAt: old, queue: "another-application");

        var deleted = await Retention().CleanAbandonedAsync([Queue], Month, CancellationToken.None);

        Assert.Equal(1, deleted);
        Assert.Equal(
            ["recent-delivery", "history-slice", "period", "still-trying", "stepped-aside", "waiting-for-years"],
            (await JobsAsync()).Select(job => job.DedupKey));
        Assert.Equal(1, await ScalarAsync<long>($"SELECT count(*) FROM {Schema}.jobs WHERE queue = 'another-application'"));
    }

    [PostgresFact]
    public async Task Rate_buckets_nobody_used_for_a_month_are_deleted_and_the_rest_stay()
    {
        await InsertBucketAsync("api", "idle-account", Now.AddDays(-45));
        await InsertBucketAsync("api", "busy-account", Now.AddMinutes(-5));
        await InsertBucketAsync("another-budget", "idle-elsewhere", Now.AddDays(-45));

        var deleted = await Retention().CleanIdleBucketsAsync(["api"], CancellationToken.None);

        Assert.Equal(1, deleted);
        Assert.Equal(
            ["another-budget/idle-elsewhere", "api/busy-account"],
            await ColumnAsync($"SELECT budget || '/' || key FROM {Schema}.rate_buckets ORDER BY 1"));
    }

    [PostgresFact]
    public async Task A_bucket_a_request_is_using_is_not_deleted_under_it()
    {
        await InsertBucketAsync("api", "returning-account", Now.AddDays(-45));
        var sql = new BudgetSql(Schema);

        await using (var connection = await Store.DataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var seed = new NpgsqlCommand(sql.Seed, connection, transaction);
            seed.Parameters.AddWithValue("budget", "api");
            seed.Parameters.AddWithValue("key", "returning-account");
            seed.Parameters.AddWithValue("burst", 10d);
            seed.Parameters.AddWithValue("now", Now.UtcDateTime);
            seed.Parameters.AddWithValue("start_rate", 1d);
            await seed.ExecuteNonQueryAsync();

            Assert.Equal(0, await Retention().CleanIdleBucketsAsync(["api"], CancellationToken.None));
            await transaction.CommitAsync();
        }

        Assert.Equal(1, await Retention().CleanIdleBucketsAsync(["api"], CancellationToken.None));
    }

    [PostgresFact]
    public async Task A_deleted_bucket_is_made_again_full_when_a_request_needs_it()
    {
        await InsertBucketAsync("api", "returning-account", Now.AddDays(-45));
        await Retention().CleanIdleBucketsAsync(["api"], CancellationToken.None);

        var reservation = await Budgets().ReserveAsync(
            new BudgetDescription("api", 10, TimeSpan.FromSeconds(1), 10), "returning-account", Now, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.True(reservation.Granted);
        Assert.Equal(TimeSpan.Zero, reservation.Wait);
    }

    private Task InsertBucketAsync(string budget, string key, DateTimeOffset usedAt) =>
        ExecuteAsync(
            $"""
            INSERT INTO {Schema}.rate_buckets (budget, key, tokens, refilled_at, updated_at)
            VALUES ('{budget}', '{key}', 10, '{usedAt:O}'::timestamptz, '{usedAt:O}'::timestamptz)
            """);

    private async Task<List<string>> ColumnAsync(string statement)
    {
        await using var command = Store.DataSource.CreateCommand(statement);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();

        // Sequential: reading rows from one data reader.
        while (await reader.ReadAsync())
            values.Add(reader.GetString(0));

        return values;
    }

    private BudgetStore Budgets() => new(Store.DataSource, new BudgetSql(Schema));

    [PostgresFact]
    public async Task Each_clean_up_is_recorded_for_the_monitor_with_what_it_deleted()
    {
        var month = Now.AddDays(-40);
        await InsertRowAsync("a", JobMode.Recurring, JobStatus.Completed, month, key: "old", completedAt: month);
        await InsertRowAsync("a", JobMode.Manual, JobStatus.Abandoned, month, key: "given-up", completedAt: month);
        await InsertRowAsync("a", JobMode.Recurring, JobStatus.Completed, Now.AddDays(-2), key: "kept", completedAt: Now.AddDays(-2));
        await InsertBucketAsync("api", "idle-account", month);
        await ExecuteAsync($"INSERT INTO {Schema}.coverage (queue, owner, type) VALUES ('{Queue}', 'a', 'orders')");
        var health = new Monitoring.HealthSignals();

        await Retention(health).CleanOnceAsync([Queue], [Queue], ["api"], CancellationToken.None);
        var report = await new MonitorStore(Store.DataSource, new MonitorSql(Schema)).StorageAsync(Now, CancellationToken.None);

        var run = Assert.Single(report.CleanUps);
        Assert.Equal(("shop", Now, true, 1, 1, 1, (string?)null),
            (run.Application, run.RanAt, run.Succeeded, run.CompletedDeleted, run.AbandonedDeleted, run.BucketsDeleted, run.Failure));
        var queue = Assert.Single(report.Queues);
        Assert.Equal((Queue, (DateTimeOffset?)Now.AddDays(-2), (DateTimeOffset?)null), (queue.Queue, queue.OldestCompletedAt, queue.OldestAbandonedAt));
        Assert.Contains(report.Tables, table => table.Table == "jobs" && table.TotalBytes > 0);
        Assert.Contains(report.Tables, table => table.Table == "cleanups");
        Assert.Null(health.CleanUpFailingSince);
    }

    [PostgresFact]
    public async Task A_period_set_from_the_monitor_wins_over_the_setting_and_a_missing_one_keeps_it()
    {
        await InsertRowAsync("a", JobMode.Recurring, JobStatus.Completed, Now.AddDays(-2), key: "two-days", completedAt: Now.AddDays(-2));
        await InsertRowAsync("a", JobMode.Manual, JobStatus.Abandoned, Now.AddDays(-20), key: "given-up", completedAt: Now.AddDays(-20));
        await ExecuteAsync(
            $"""
            INSERT INTO {Schema}.retention (application, keep_completed, keep_abandoned, changed_by, reason, changed_at)
            VALUES ('shop', interval '1 day', NULL, 'ops', 'the table grows', now())
            """);

        await Retention().CleanOnceAsync([Queue], [Queue], [], CancellationToken.None);
        var run = Assert.Single((await new MonitorStore(Store.DataSource, new MonitorSql(Schema)).StorageAsync(Now, CancellationToken.None)).CleanUps);

        Assert.Equal(["given-up"], (await JobsAsync()).Select(job => job.DedupKey));
        Assert.Equal((1, 0, (TimeSpan?)TimeSpan.FromDays(1), (TimeSpan?)TimeSpan.FromDays(30)),
            (run.CompletedDeleted, run.AbandonedDeleted, run.KeepCompletedJobs, run.KeepAbandonedJobs));
    }

    [PostgresFact]
    public async Task A_clean_up_that_fails_is_recorded_by_kind_and_the_others_steps_still_run()
    {
        await InsertBucketAsync("api", "idle-account", Now.AddDays(-40));
        await ExecuteAsync($"ALTER TABLE {Schema}.jobs RENAME TO jobs_gone");
        var health = new Monitoring.HealthSignals();

        try
        {
            await Retention(health).CleanOnceAsync([Queue], [Queue], ["api"], CancellationToken.None);
        }
        finally
        {
            await ExecuteAsync($"ALTER TABLE {Schema}.jobs_gone RENAME TO jobs");
        }

        var run = Assert.Single((await new MonitorStore(Store.DataSource, new MonitorSql(Schema)).StorageAsync(Now, CancellationToken.None)).CleanUps);
        Assert.Equal((false, 1, "PostgresException"), (run.Succeeded, run.BucketsDeleted, run.Failure));
        Assert.Equal(Now, health.CleanUpFailingSince);
    }

    private RetentionService Retention(Monitoring.HealthSignals? health = null) =>
        new(
            new SyncLaneOptions(),
            Store,
            Budgets(),
            new Instances.InstanceIdentity("test:1:abc", "test", "shop", "", "0.0.0"),
            health ?? new Monitoring.HealthSignals(),
            new Instances.RoleSwitch(),
            new ManualClock(Now),
            NullLogger<RetentionService>.Instance);
}
