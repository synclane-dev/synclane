using SyncLane.Storage;
using SyncLane.Tests.Support;

namespace SyncLane.Tests;

/// <summary>
/// Owners an owner source no longer lists: when each was last listed, and how many of a queue count as missing. Nothing
/// here deletes anything.
/// </summary>
public class MissingOwnerTests : PostgresTest
{
    private static readonly DateTimeOffset Now = new(2026, 8, 10, 12, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task A_planning_round_records_when_it_listed_an_owner_at_most_once_a_day()
    {
        await ListAsync(Now, new JobOwner("a", null, "Shop A"));
        await ListAsync(Now.AddHours(1), new JobOwner("a", null, "Shop A, renamed"));
        var withinADay = await OwnerAsync("a");
        await ListAsync(Now.AddHours(25), new JobOwner("a", null, "Shop A, renamed"));
        var nextDay = await OwnerAsync("a");

        Assert.Equal(("Shop A, renamed", Now, Now.AddHours(1)), withinADay);
        Assert.Equal(("Shop A, renamed", Now.AddHours(25), Now.AddHours(1)), nextDay);
    }

    [PostgresFact]
    public async Task An_owner_a_job_was_enqueued_for_by_hand_is_not_counted_as_listed()
    {
        await Store.EnqueueOneAsync(Queue, Planned("by-hand", mode: JobMode.Manual, key: "upload:1"), "Shop B", null, Now, CancellationToken.None);

        Assert.Equal(0, await ScalarAsync<long>($"SELECT count(*) FROM {Schema}.owners WHERE listed_at IS NOT NULL"));
    }

    [PostgresFact]
    public async Task Owners_not_listed_for_ninety_days_are_counted_and_a_queue_filled_by_hand_has_none()
    {
        await ExecuteAsync($"UPDATE {Schema}.migrations SET applied_at = '{Now.AddDays(-200):O}' WHERE version = 20");
        await ListAsync(Now.AddDays(-10), new JobOwner("stays", null, null));
        await ListAsync(Now.AddDays(-100), new JobOwner("left", null, null));
        await ExecuteAsync($"INSERT INTO {Schema}.owners (queue, owner, updated_at) VALUES ('{Queue}', 'before-upgrade', now())");
        await ExecuteAsync($"INSERT INTO {Schema}.owners (queue, owner, updated_at) VALUES ('deliveries', 'by-hand', now())");
        await ExecuteAsync($"INSERT INTO {Schema}.coverage (queue, owner, type) VALUES ('{Queue}', 'stays', 'orders'), ('deliveries', 'by-hand', 'upload')");

        var counted = await Store.MissingOwnersAsync(Queue, Now - StorageReport.MissingAfter, CancellationToken.None);
        var report = await new MonitorStore(Store.DataSource, new MonitorSql(Schema)).StorageAsync(Now, CancellationToken.None);

        Assert.Equal(2, counted);
        Assert.Equal(
            [("deliveries", 0), (Queue, 2)],
            report.Queues.Select(queue => (queue.Queue, queue.MissingOwners)).OrderBy(queue => queue.Item1, StringComparer.Ordinal));
    }

    private async Task ListAsync(DateTimeOffset at, params JobOwner[] owners) =>
        await Store.GetCoverageAsync(Queue, owners, at, CancellationToken.None);

    private async Task<(string? Name, DateTimeOffset ListedAt, DateTimeOffset UpdatedAt)> OwnerAsync(string owner)
    {
        await using var command = Store.DataSource.CreateCommand(
            $"SELECT name, listed_at, updated_at FROM {Schema}.owners WHERE queue = '{Queue}' AND owner = '{owner}'");
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetFieldValue<DateTimeOffset>(2));
    }
}
