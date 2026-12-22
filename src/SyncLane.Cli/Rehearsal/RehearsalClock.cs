using System.Diagnostics;

namespace SyncLane.Cli.Rehearsal;

/// <summary>
/// A clock that jumps. While anything works, time stands still; once nothing does, it moves straight to the next timer.
/// Work is a running or queued thread pool item, or a question to the database that has no answer yet, which each
/// <see cref="DatabaseDoor"/> tells.
/// </summary>
/// <remarks>
/// It never jumps over work. Work that does not end within <see cref="Patience"/> of real time breaks the clock, and
/// the rehearsal is then worth nothing: a jump over a slow commit would show faults that no real run has.
/// </remarks>
internal sealed class RehearsalClock : TimeProvider, IDisposable
{
    private const int QuietLooks = 12;

    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly Lock _gate = new();
    private readonly PriorityQueue<(Timer Timer, long Version), (long Due, long Order)> _due = new();
    private readonly TaskCompletionSource<string> _broken = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _now;
    private long _order;
    private long _jumps;
    private int _held;
    private int _taken;
    private volatile bool _stopped;

    private RehearsalClock(DateTimeOffset start, int taken)
    {
        _now = start.UtcTicks;
        _taken = taken;
    }

    /// <summary>
    /// Makes a clock that stands at <paramref name="start"/>. Await it before the rehearsal does anything: it first looks
    /// how many threads of the pool the process keeps for itself, as a test runner or a server reading its input does,
    /// so that they are not taken for work.
    /// </summary>
    public static Task<RehearsalClock> CreateAsync(DateTimeOffset start)
    {
        var made = new TaskCompletionSource<RehearsalClock>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            // The fewest of many looks: what is busy only for a moment is not kept.
            var taken = int.MaxValue;
            for (var look = 0; look < 50; look++)
            {
                Thread.Sleep(1);
                taken = Math.Min(taken, BusyThreads());
            }

            made.SetResult(new RehearsalClock(start, taken));
        }) { IsBackground = true, Name = "rehearsal clock" }.Start();
        return made.Task;
    }

    /// <summary>Ends when something worked for so long that the clock could not go on, and says what it was.</summary>
    public Task<string> Broken => _broken.Task;

    public long Jumps => Interlocked.Read(ref _jumps);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public void Start() => new Thread(Pump) { IsBackground = true, Name = "rehearsal clock" }.Start();

    /// <summary>Time stands still until <see cref="Release"/>.</summary>
    public void Hold() => Interlocked.Increment(ref _held);

    public void Release() => Interlocked.Decrement(ref _held);

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _now), TimeSpan.Zero);

    public override long GetTimestamp() => Interlocked.Read(ref _now);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        CreateTimer(callback, state, dueTime, period, static () => false);

    /// <summary>A timer that never fires once <paramref name="isDead"/> says its process is gone.</summary>
    public ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period, Func<bool> isDead)
    {
        var timer = new Timer(this, callback, state, isDead);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Dispose() => _stopped = true;

    private void Pump()
    {
        while (!_stopped)
        {
            if (!WaitUntilIdle())
            {
                _broken.TrySetResult(Volatile.Read(ref _held) > 0 ? "an answer of the database"
                    : "work on this machine that did not end");
                return;
            }

            if (Next() is { } timer)
                ThreadPool.UnsafeQueueUserWorkItem(static timer => timer.Fire(), timer, preferLocal: false);
            else
                Thread.Sleep(1);
        }
    }

    /// <summary>Moves to the next timer and takes it, or returns <c>null</c> when none waits.</summary>
    private Timer? Next()
    {
        lock (_gate)
        {
            while (_due.TryDequeue(out var next, out var at))
            {
                var timer = next.Timer;
                if (next.Version != timer.Version || timer.IsDead)
                    continue;

                if (at.Due > _now)
                {
                    Interlocked.Exchange(ref _now, at.Due);
                    Interlocked.Increment(ref _jumps);
                }

                timer.Version++;
                if (timer.Period > 0)
                    Schedule(timer, _now + timer.Period);

                return timer;
            }

            return null;
        }
    }

    /// <summary>
    /// Several looks in a row, because work passes from one thread to another and is nowhere to be seen for a moment.
    /// </summary>
    private bool WaitUntilIdle()
    {
        var since = Stopwatch.GetTimestamp();
        var quiet = 0;
        var completed = -1L;
        while (quiet < QuietLooks)
        {
            var busy = BusyThreads();

            // A thread the process gave back is one more that can only be busy with the rehearsal.
            _taken = Math.Min(_taken, busy);
            var done = ThreadPool.CompletedWorkItemCount;
            var idle = busy == _taken && ThreadPool.PendingWorkItemCount == 0 && Volatile.Read(ref _held) == 0 && done == completed;
            completed = done;
            quiet = idle ? quiet + 1 : 0;
            if (_stopped)
                return true;

            var waited = Stopwatch.GetElapsedTime(since);
            if (waited > Patience)
                return false;

            // Spinning finds the end of short work at once; work that takes milliseconds is not worth a core.
            if (waited > TimeSpan.FromMilliseconds(5) && !idle)
                Thread.Sleep(0);
            else
                Thread.SpinWait(200);
        }

        return true;
    }

    private static int BusyThreads()
    {
        ThreadPool.GetMaxThreads(out var most, out _);
        ThreadPool.GetAvailableThreads(out var free, out _);
        return most - free;
    }

    private void Schedule(Timer timer, long at) => _due.Enqueue((timer, timer.Version), (at, _order++));

    private sealed class Timer(RehearsalClock clock, TimerCallback callback, object? state, Func<bool> isDead) : ITimer
    {
        private readonly ExecutionContext? _context = ExecutionContext.Capture();

        public long Version { get; set; }

        public long Period { get; private set; }

        public bool IsDead => isDead();

        public void Fire()
        {
            if (IsDead)
                return;

            if (_context is null)
                callback(state);
            else
                ExecutionContext.Run(_context, static timer => ((Timer)timer!).Call(), this);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                Version++;
                Period = period > TimeSpan.Zero ? period.Ticks : 0;
                if (dueTime >= TimeSpan.Zero)
                    clock.Schedule(this, clock._now + dueTime.Ticks);
            }

            return true;
        }

        public void Dispose()
        {
            lock (clock._gate)
                Version++;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        private void Call() => callback(state);
    }
}

/// <summary>
/// The clock as one process sees it. Once the process is dead its timers never fire again; while it is frozen, as a
/// suspended machine or container is, they wait until it wakes.
/// </summary>
internal sealed class ProcessClock(RehearsalClock clock) : TimeProvider
{
    /// <summary>A process that wakes goes on with what it held before it looks at its timers, or it would give up what it has.</summary>
    private static readonly long TimersAfterWaking = TimeSpan.FromMilliseconds(100).Ticks;

    private readonly Lock _gate = new();
    private TaskCompletionSource? _page;
    private TimeSpan? _freezeFor;
    private long _frozenUntil;
    private volatile bool _dead;

    public bool IsDead => _dead;

    public override long TimestampFrequency => clock.TimestampFrequency;

    public void Kill() => _dead = true;

    /// <summary>Ends when the process next holds a page of the API, at the earliest moment it can work on it.</summary>
    public Task NextPage() => NextPage(null);

    /// <summary>As <see cref="NextPage()"/>, and freezes the process at that moment, with the page in hand.</summary>
    public Task FreezeAtNextPage(TimeSpan lasting) => NextPage(lasting);

    /// <summary>A page reached the process. Says how long the process stands still with it, or <c>null</c> when it goes on.</summary>
    public TimeSpan? PageArrived()
    {
        lock (_gate)
        {
            var freeze = _freezeFor;
            _freezeFor = null;
            if (freeze is { } lasting)
                Interlocked.Exchange(ref _frozenUntil, clock.GetTimestamp() + lasting.Ticks);

            _page?.TrySetResult();
            _page = null;
            return freeze;
        }
    }

    public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

    public override long GetTimestamp() => clock.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        clock.CreateTimer(given =>
        {
            var left = Interlocked.Read(ref _frozenUntil) - clock.GetTimestamp();
            if (left > 0)
                clock.CreateTimer(callback, given, TimeSpan.FromTicks(left + TimersAfterWaking), Timeout.InfiniteTimeSpan, () => _dead);
            else
                callback(given);
        }, state, dueTime, period, () => _dead);

    private Task NextPage(TimeSpan? freeze)
    {
        lock (_gate)
        {
            _freezeFor = freeze;
            _page ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _page.Task;
        }
    }
}
