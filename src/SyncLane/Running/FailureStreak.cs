namespace SyncLane.Running;

/// <summary>
/// Failures in a row of the worker slots of one process, so a database outage is told once as it starts and once as it
/// ends, not by every slot at every poll. Slots only fail when the database does: a handler's failure is the job's.
/// </summary>
internal sealed class FailureStreak(TimeProvider time)
{
    private readonly Lock _gate = new();
    private int _failures;
    private DateTimeOffset _since;

    /// <summary>Counts a failure. Returns <c>true</c> for the first one of a streak, the one worth telling.</summary>
    public bool Failed()
    {
        lock (_gate)
        {
            if (_failures++ == 0)
                _since = time.GetUtcNow();

            return _failures == 1;
        }
    }

    /// <summary>Ends the streak, if there was one: how many failures it had and how long it lasted.</summary>
    public (int Failures, TimeSpan Lasted)? Succeeded()
    {
        if (Volatile.Read(ref _failures) == 0)
            return null;

        lock (_gate)
        {
            if (_failures == 0)
                return null;

            var ended = (_failures, time.GetUtcNow() - _since);
            _failures = 0;
            return ended;
        }
    }
}
