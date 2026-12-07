using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SyncLane.Storage;

/// <summary>
/// Deletes completed recurring and manual jobs older than <see cref="SyncLaneOptions.KeepCompletedJobs"/>, and manual jobs
/// given up longer ago than <see cref="SyncLaneOptions.KeepAbandonedJobs"/>, while the planner is on: when it comes on,
/// and then every hour. Only the declared queues are cleaned, so instances of other applications sharing the table keep
/// their own rules. Batches are small and skip locked rows, so several instances can clean at once without waiting.
/// </summary>
internal sealed partial class RetentionService(
    SyncLaneOptions options, JobStore store, Instances.RoleSwitch roles, TimeProvider time, ILogger<RetentionService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    internal const int BatchSize = 1000;

    /// <summary>
    /// How long hourly counts and the operators' actions are kept. Both are small, so a year and more costs little, and an
    /// audit can look back that far.
    /// </summary>
    internal static readonly TimeSpan KeepStats = TimeSpan.FromDays(400);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if ((options.KeepCompletedJobs is null && options.KeepAbandonedJobs is null) || options.Queues.Count == 0)
            return;

        var queues = options.Queues.Select(queue => queue.Name).ToArray();
        var unordered = AbandonedQueues(options);
        try
        {
            // Sequential: a switch loop; clean-up runs while the planner is on and waits while it is off.
            while (!stoppingToken.IsCancellationRequested)
            {
                var on = await roles.PlannerOnAsync(stoppingToken);
                using var cleaning = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, on);
                try
                {
                    await CleanWhileOnAsync(queues, unordered, cleaning.Token);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CleanWhileOnAsync(string[] queues, string[] unordered, CancellationToken cleaning)
    {
        using var timer = new PeriodicTimer(Interval, time);

        // Sequential: a timer loop; one clean-up per interval.
        do
        {
            if (options.KeepCompletedJobs is { } keepCompleted)
                await CleanAsync(queues, keepCompleted, cleaning);

            if (options.KeepAbandonedJobs is { } keepAbandoned && unordered.Length > 0)
                await CleanAbandonedAsync(unordered, keepAbandoned, cleaning);
        }
        while (await timer.WaitForNextTickAsync(cleaning));
    }

    /// <summary>Deletes everything that is due, one batch after the other. Returns how many jobs were deleted.</summary>
    internal async Task<int> CleanAsync(IReadOnlyList<string> queues, TimeSpan keep, CancellationToken cancellationToken)
    {
        var deleted = 0;
        try
        {
            var before = time.GetUtcNow() - keep;
            int batch;

            // Sequential: the next batch is only needed when this one came back full.
            do
            {
                batch = await store.DeleteCompletedAsync(queues, before, BatchSize, cancellationToken);
                deleted += batch;
            }
            while (batch == BatchSize);

            await store.DeleteOldStatsAsync(time.GetUtcNow() - KeepStats, time.GetUtcNow(), cancellationToken);

            if (deleted > 0)
                LogDeleted(deleted, keep);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailed(exception, deleted);
        }

        return deleted;
    }

    /// <summary>
    /// The queues whose abandoned manual jobs may be deleted: every queue but the ordered ones, where an abandoned job
    /// holds its lane until a person skips it, and deleting it would decide that for them.
    /// </summary>
    internal static string[] AbandonedQueues(SyncLaneOptions options) =>
        options.Queues.Where(queue => !queue.Ordered).Select(queue => queue.Name).ToArray();

    /// <summary>
    /// Deletes manual jobs given up before <paramref name="keep"/>, one batch after the other, in queues that are not
    /// ordered. Returns how many were deleted.
    /// </summary>
    internal async Task<int> CleanAbandonedAsync(IReadOnlyList<string> queues, TimeSpan keep, CancellationToken cancellationToken)
    {
        var deleted = 0;
        try
        {
            var before = time.GetUtcNow() - keep;
            int batch;

            // Sequential: the next batch is only needed when this one came back full.
            do
            {
                batch = await store.DeleteAbandonedAsync(queues, before, BatchSize, cancellationToken);
                deleted += batch;
            }
            while (batch == BatchSize);

            if (deleted > 0)
                LogAbandonedDeleted(deleted, keep);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogAbandonedFailed(exception, deleted);
        }

        return deleted;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Deleted} completed jobs older than {Keep}.")]
    private partial void LogDeleted(int deleted, TimeSpan keep);

    [LoggerMessage(Level = LogLevel.Error, Message = "Deleting old completed jobs stopped after {Deleted} and is tried again in an hour.")]
    private partial void LogFailed(Exception exception, int deleted);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Deleted} manual jobs that were given up more than {Keep} ago and never requeued.")]
    private partial void LogAbandonedDeleted(int deleted, TimeSpan keep);

    [LoggerMessage(Level = LogLevel.Error, Message = "Deleting old abandoned manual jobs stopped after {Deleted} and is tried again in an hour.")]
    private partial void LogAbandonedFailed(Exception exception, int deleted);
}
