using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SyncLane.Storage;

/// <summary>
/// Deletes completed recurring and manual jobs older than <see cref="SyncLaneOptions.KeepCompletedJobs"/>, and manual jobs
/// given up longer ago than <see cref="SyncLaneOptions.KeepAbandonedJobs"/>, and rate buckets nobody used for
/// <see cref="IdleBuckets"/>, while the planner is on: when it comes on, and then every hour. Only the declared queues are cleaned, so instances of other applications sharing the table keep
/// their own rules. Batches are small and skip locked rows, so several instances can clean at once without waiting.
/// </summary>
internal sealed partial class RetentionService(
    SyncLaneOptions options,
    JobStore store,
    BudgetStore budgets,
    Instances.InstanceIdentity identity,
    Monitoring.HealthSignals health,
    Instances.RoleSwitch roles,
    TimeProvider time,
    ILogger<RetentionService> logger)
    : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    internal const int BatchSize = 1000;

    /// <summary>
    /// How long a rate bucket may go unused before it is deleted. A request that needs it again makes it again, full and
    /// at the budget's starting rate, as for a key never used: after a month, what it remembered says nothing about now.
    /// </summary>
    internal static readonly TimeSpan IdleBuckets = TimeSpan.FromDays(30);

    /// <summary>The kind of the first failure of the clean-up under way; <c>null</c> while every step finished.</summary>
    private string? _failure;

    /// <summary>The missing owners last logged per queue, so the log says it when the number changes, not every hour.</summary>
    private readonly Dictionary<string, int> _missingLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// How long hourly counts and the operators' actions are kept. Both are small, so a year and more costs little, and an
    /// audit can look back that far.
    /// </summary>
    internal static readonly TimeSpan KeepStats = TimeSpan.FromDays(400);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Queues.Count == 0)
            return;

        var queues = options.Queues.Select(queue => queue.Name).ToArray();
        var unordered = AbandonedQueues(options);
        var budgetNames = options.DescribeBudgets().Select(budget => budget.Name).ToArray();
        try
        {
            // Sequential: a switch loop; clean-up runs while the planner is on and waits while it is off.
            while (!stoppingToken.IsCancellationRequested)
            {
                var on = await roles.PlannerOnAsync(stoppingToken);
                using var cleaning = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, on);
                try
                {
                    await CleanWhileOnAsync(queues, unordered, budgetNames, cleaning.Token);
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

    private async Task CleanWhileOnAsync(string[] queues, string[] unordered, string[] budgetNames, CancellationToken cleaning)
    {
        var planned = options.Queues.Where(queue => queue.OwnerSource is not null).Select(queue => queue.Name).ToArray();
        await CleanWhileOnAsync(queues, unordered, budgetNames, planned, cleaning);
    }

    private async Task CleanWhileOnAsync(
        string[] queues, string[] unordered, string[] budgetNames, string[] planned, CancellationToken cleaning)
    {
        using var timer = new PeriodicTimer(Interval, time);

        // Sequential: a timer loop; one clean-up per interval.
        do
        {
            await CleanOnceAsync(queues, unordered, budgetNames, cleaning);
            await NoteMissingOwnersAsync(planned, cleaning);
        }
        while (await timer.WaitForNextTickAsync(cleaning));
    }

    /// <summary>
    /// Runs every step once, then records what it deleted and whether it finished, for <see cref="ISyncLaneMonitor.GetStorageAsync"/>
    /// and the health check. A step that fails does not stop the others.
    /// </summary>
    internal async Task CleanOnceAsync(
        IReadOnlyList<string> queues, IReadOnlyList<string> unordered, IReadOnlyList<string> budgetNames, CancellationToken cancellationToken)
    {
        _failure = null;
        var (keepCompleted, keepAbandoned) = await PeriodsAsync(cancellationToken);
        var completed = keepCompleted is { } completedAfter ? await CleanAsync(queues, completedAfter, cancellationToken) : 0;
        var abandoned = keepAbandoned is { } abandonedAfter && unordered.Count > 0
            ? await CleanAbandonedAsync(unordered, abandonedAfter, cancellationToken)
            : 0;
        var buckets = budgetNames.Count > 0 ? await CleanIdleBucketsAsync(budgetNames, cancellationToken) : 0;

        var now = time.GetUtcNow();
        if (_failure is null)
            health.CleanedUp();
        else
            health.CleanUpFailed(now);

        try
        {
            await store.RecordCleanUpAsync(
                identity.Application, now, completed, abandoned, buckets, _failure, keepCompleted, keepAbandoned, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogRecordFailed(exception);
        }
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
            _failure ??= exception.GetType().Name;
            LogFailed(exception, deleted);
        }

        return deleted;
    }

    /// <summary>
    /// Says in the log how many owners of each queue an owner source plans have not been listed for
    /// <see cref="StorageReport.MissingAfter"/>, when that number changes. Deletes nothing: an owner that left is
    /// forgotten with <see cref="ISyncLane.ForgetOwnerAsync"/>.
    /// </summary>
    internal async Task NoteMissingOwnersAsync(IReadOnlyList<string> planned, CancellationToken cancellationToken)
    {
        var before = time.GetUtcNow() - StorageReport.MissingAfter;
        try
        {
            var counts = await Task.WhenAll(planned.Select(queue => store.MissingOwnersAsync(queue, before, cancellationToken)));
            for (var i = 0; i < planned.Count; i++)
            {
                var queue = planned[i];
                if (_missingLogged.TryGetValue(queue, out var logged) ? logged == counts[i] : counts[i] == 0)
                    continue;

                _missingLogged[queue] = counts[i];
                if (counts[i] > 0)
                    LogMissingOwners(counts[i], queue, StorageReport.MissingAfter.Days);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogMissingFailed(exception);
        }
    }

    /// <summary>
    /// The periods this clean-up keeps jobs for: what an operator set for the application from the monitor, and where
    /// nothing is set, the application's own settings. A read that fails keeps the settings, and counts as a failure.
    /// </summary>
    private async Task<(TimeSpan? KeepCompleted, TimeSpan? KeepAbandoned)> PeriodsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (completed, abandoned) = await store.RetentionAsync(identity.Application, cancellationToken);
            return (completed ?? options.KeepCompletedJobs, abandoned ?? options.KeepAbandonedJobs);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _failure ??= exception.GetType().Name;
            LogPeriodsFailed(exception);
            return (options.KeepCompletedJobs, options.KeepAbandonedJobs);
        }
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
            _failure ??= exception.GetType().Name;
            LogAbandonedFailed(exception, deleted);
        }

        return deleted;
    }

    /// <summary>Deletes the buckets of the budgets named that nobody used for <see cref="IdleBuckets"/>. Returns how many.</summary>
    internal async Task<int> CleanIdleBucketsAsync(IReadOnlyList<string> budgetNames, CancellationToken cancellationToken)
    {
        var deleted = 0;
        try
        {
            var before = time.GetUtcNow() - IdleBuckets;
            int batch;

            // Sequential: the next batch is only needed when this one came back full.
            do
            {
                batch = await budgets.DeleteIdleAsync(budgetNames, before, BatchSize, cancellationToken);
                deleted += batch;
            }
            while (batch == BatchSize);

            if (deleted > 0)
                LogBucketsDeleted(deleted, IdleBuckets);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _failure ??= exception.GetType().Name;
            LogBucketsFailed(exception, deleted);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Missing} owners of queue {Queue} have not been listed by its owner source for {Days} days, most likely accounts that left. Their rows stay until you call ForgetOwnerAsync for each; GetStorageAsync counts them.")]
    private partial void LogMissingOwners(int missing, string queue, int days);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Counting the owners an owner source no longer lists failed; it is tried again within the hour.")]
    private partial void LogMissingFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The retention set from the monitor could not be read; this clean-up keeps the application's settings.")]
    private partial void LogPeriodsFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The latest clean-up ran but could not be recorded for the monitor; it is recorded again within the hour.")]
    private partial void LogRecordFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Deleted} rate buckets nobody used for {Idle}; a request that needs one again starts it full.")]
    private partial void LogBucketsDeleted(int deleted, TimeSpan idle);

    [LoggerMessage(Level = LogLevel.Error, Message = "Deleting idle rate buckets stopped after {Deleted} and is tried again in an hour.")]
    private partial void LogBucketsFailed(Exception exception, int deleted);
}
