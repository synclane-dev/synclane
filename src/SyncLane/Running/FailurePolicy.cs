namespace SyncLane.Running;

/// <summary>
/// Decides what a failed attempt means. A job retries with a growing delay, is deferred when its regular attempts
/// are used up, and is abandoned when the deferred attempt fails too.
/// </summary>
internal static class FailurePolicy
{
    public static FailureOutcome Decide(QueueOptions queue, int attempt, Exception exception, DateTimeOffset now, long jobId)
    {
        if (Find<JobAbandonedException>(exception) is not null || attempt > queue.MaxAttempts)
            return new FailureOutcome(JobStatus.Abandoned, now);

        if (attempt == queue.MaxAttempts)
            return new FailureOutcome(JobStatus.Deferred, now);

        return new FailureOutcome(JobStatus.Failed, now + Delay(queue, attempt, exception, jobId));
    }

    /// <summary>
    /// The wait before the next attempt. A failure's wait is spread by up to a fifth of itself, by job: an outage fails
    /// every owner's job within seconds, and without the spread they would all try again in the same second when it ends.
    /// It
    /// comes on top of the longest delay too: cut off there, jobs that failed together in a long outage would all sleep and
    /// wake as one, with nobody awake in between to notice that the outage is over. The spread comes from the job's id, so a
    /// job always waits the same and tests can count on it, and it only adds, so no job runs out of attempts sooner than the
    /// delays promise.
    /// </summary>
    public static TimeSpan Delay(QueueOptions queue, int attempt, Exception exception, long jobId)
    {
        if (Find<JobThrottledException>(exception) is not { } throttled)
        {
            var delay = Backoff(attempt, queue.RetryBaseDelay, queue.RetryMaxDelay);
            return delay + TimeSpan.FromTicks((long)(delay.Ticks * Spread(jobId)));
        }

        return throttled.RetryAfter ?? Backoff(attempt, queue.ThrottleBaseDelay, queue.ThrottleMaxDelay);
    }

    /// <summary>A share between 0 and 0.2 that looks random across jobs and never changes for one.</summary>
    public static double Spread(long jobId) => (((ulong)jobId * 0x9E3779B97F4A7C15UL) >> 44) / (double)(1UL << 20) * 0.2;

    public static TimeSpan Backoff(int attempt, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        var ticks = baseDelay.Ticks * Math.Pow(2, Math.Max(attempt - 1, 0));
        return ticks < maxDelay.Ticks ? TimeSpan.FromTicks((long)ticks) : maxDelay;
    }

    public static bool IsThrottle(Exception exception) => Find<JobThrottledException>(exception) is not null;

    /// <summary>The wait, when the job only has to wait and the attempt does not count.</summary>
    public static TimeSpan? Postponement(Exception exception) => Find<JobPostponedException>(exception)?.Delay;

    private static TException? Find<TException>(Exception exception) where TException : Exception
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TException found)
                return found;
        }

        return null;
    }
}
