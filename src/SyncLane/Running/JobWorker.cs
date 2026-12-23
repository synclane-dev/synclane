using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SyncLane.Instances;
using SyncLane.Monitoring;
using SyncLane.Storage;

namespace SyncLane.Running;

/// <summary>
/// Runs the worker slots of every queue while the workers are on. A slot takes one job, runs it to an end and takes the
/// next; when nothing is due it waits for the poll interval, or less when a job is created or put back in line on its
/// queue, from any instance. When the workers are switched off, the slots stop as they do at shutdown: each running job
/// is handed back with its cursor, without using an attempt.
/// </summary>
internal sealed partial class JobWorker(
    SyncLaneOptions options,
    JobStore store,
    JobRunner runner,
    InstanceIdentity identity,
    JobChangeFeed changes,
    RunningJobs running,
    RoleSwitch roles,
    TimeProvider time,
    ILogger<JobWorker> logger)
    : BackgroundService
{
    private readonly QueueSignals _signals = new();

    private readonly FailureStreak _streak = new(time);

    private const double JitterShare = 0.25;

    private readonly string _host = identity.Id;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Sequential: a switch loop; the slots run while the workers are on and wait while they are off.
            while (!stoppingToken.IsCancellationRequested)
            {
                var on = await roles.WorkersOnAsync(stoppingToken);
                using var working = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, on);
                await RunSlotsAsync(working.Token);
                if (!stoppingToken.IsCancellationRequested)
                    LogSwitchedOff(_host);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunSlotsAsync(CancellationToken working)
    {
        var slots = options.Queues
            .SelectMany(queue => Enumerable.Range(1, queue.Concurrency)
                .Select(slot => RunSlotAsync(queue, $"{_host}/{queue.Name}#{slot}", working)))
            .ToArray();

        LogStarted(_host, slots.Length, options.Queues.Count);
        changes.Started += WakeAll;
        try
        {
            await Task.WhenAll([.. slots, WakeOnNewWorkAsync(working), ObeyPausesAsync(working)]);
        }
        finally
        {
            changes.Started -= WakeAll;
        }
    }

    /// <summary>
    /// Has every idle slot look once when the feed starts to listen. The first plan is often written before that, and
    /// without this its jobs waited for the poll interval.
    /// </summary>
    private void WakeAll()
    {
        foreach (var queue in options.Queues)
            _signals.Pulse(queue.Name);
    }

    /// <summary>
    /// Cuts this process's running jobs a pause covers, the moment the pause is announced; wakes the queue's slots when it
    /// is resumed.
    /// </summary>
    private async Task ObeyPausesAsync(CancellationToken stopping)
    {
        try
        {
            // Sequential: reading the announcements in order.
            await foreach (var signal in changes.ReadPausesAsync(stopping))
            {
                if (signal.Resumed)
                    _signals.Pulse(signal.Queue);
                else if (running.Pause(signal.Queue, signal.Owner) is var cut and > 0)
                    LogCut(cut, signal.Queue);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>Wakes the slots of a queue when one of its jobs becomes pending: created, requeued, restarted or handed back.</summary>
    private async Task WakeOnNewWorkAsync(CancellationToken stopping)
    {
        try
        {
            // Sequential: reading the change feed in order.
            await foreach (var change in changes.ReadAllAsync(null, null, stopping))
            {
                if (change.Status == JobStatus.Pending)
                    _signals.Pulse(change.Queue);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    private async Task RunSlotAsync(QueueOptions queue, string worker, CancellationToken stopping)
    {
        await Task.Yield();

        // Set when the slot failed and may have left its job running: the database went away while it wrote how the job
        // ended, or before it heard which job it had taken. Without a hand-back the job's lane would stay closed until its
        // lease ran out.
        var leftBehind = false;

        // Sequential: one slot runs one job at a time by design; slots run side by side.
        while (!stopping.IsCancellationRequested)
        {
            var worked = false;
            var woken = _signals.Next(queue.Name);

            try
            {
                if (leftBehind)
                {
                    await HandBackAsync(queue, worker, stopping);
                    leftBehind = false;
                }

                worked = await RunNextAsync(queue, worker, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                leftBehind = true;
                if (_streak.Failed())
                    LogSlotFailed(exception, worker);
                else
                    LogSlotFailedAgain(exception, worker);
            }

            if (worked)
                continue;

            using var idle = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            await Task.WhenAny(Task.Delay(IdleDelay(), time, idle.Token), woken);
            await idle.CancelAsync();
        }

        if (leftBehind)
            await HandBackOnStopAsync(queue, worker);
    }

    private async Task HandBackAsync(QueueOptions queue, string worker, CancellationToken cancellationToken)
    {
        if (await store.HandBackAsync(queue.Name, worker, time.GetUtcNow(), cancellationToken) is var handedBack and > 0)
            LogHandedBack(worker, handedBack);
    }

    /// <summary>One last try as the slot stops, so a job it could not end does not wait for its lease.</summary>
    private async Task HandBackOnStopAsync(QueueOptions queue, string worker)
    {
        try
        {
            await HandBackAsync(queue, worker, CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogHandBackFailed(exception, worker, queue.LeaseDuration);
        }
    }

    private async Task<bool> RunNextAsync(QueueOptions queue, string worker, CancellationToken stopping)
    {
        var now = time.GetUtcNow();
        var job = await store.LeaseAsync(queue.Name, worker, now, now + queue.LeaseDuration, stopping, queue.Ordered);
        if (_streak.Succeeded() is var (failures, lasted))
            LogWorkingAgain(_host, failures, lasted);

        if (job is null)
            return false;

        LogLeased(worker, job.Id, job.Type, job.Owner, job.AttemptCount);
        await runner.RunAsync(queue, job, worker, stopping);
        return true;
    }

    private TimeSpan IdleDelay() =>
        options.PollInterval + options.PollInterval * (Random.Shared.NextDouble() * JitterShare);

    [LoggerMessage(Level = LogLevel.Information, Message = "A pause on queue {Queue} stopped {Cut} running jobs here.")]
    private partial void LogCut(int cut, string queue);

    [LoggerMessage(Level = LogLevel.Information, Message = "SyncLane worker {Host} was switched off; its running jobs were handed back.")]
    private partial void LogSwitchedOff(string host);

    [LoggerMessage(Level = LogLevel.Information, Message = "SyncLane worker {Host} started with {Slots} slots over {Queues} queues.")]
    private partial void LogStarted(string host, int slots, int queues);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Worker} took job {JobId} ({JobType}) of {Owner}, attempt {Attempt}.")]
    private partial void LogLeased(string worker, long jobId, string jobType, string owner, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Worker} handed back {Count} job(s) it could not finish recording. They run again from their last saved page.")]
    private partial void LogHandedBack(string worker, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Worker} stopped without handing back the job it could not finish recording. Another worker takes it over once its lease of {LeaseDuration} runs out.")]
    private partial void LogHandBackFailed(Exception exception, string worker, TimeSpan leaseDuration);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Worker} could not take or finish a job and waits before it tries again. Until a slot of this worker takes a job again, further failures are logged at Debug.")]
    private partial void LogSlotFailed(Exception exception, string worker);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Worker} still could not take or finish a job.")]
    private partial void LogSlotFailedAgain(Exception exception, string worker);

    [LoggerMessage(Level = LogLevel.Information, Message = "SyncLane worker {Host} takes jobs again, after {Failures} failed tries over {Lasted}.")]
    private partial void LogWorkingAgain(string host, int failures, TimeSpan lasted);
}
