using SyncLane.Planning;

namespace SyncLane;

/// <summary>One queue: the job types it runs, who it runs them for, and how its workers behave.</summary>
public sealed class QueueOptions
{
    private readonly List<JobType> _types = [];

    internal QueueOptions(string name) => Name = name;

    /// <summary>The queue name, written to the <c>queue</c> column.</summary>
    public string Name { get; }

    /// <summary>How many jobs of this queue one process runs at once. With 1 the queue is strictly sequential.</summary>
    public int Concurrency { get; set; } = 1;

    /// <summary>
    /// Take each lane's jobs strictly in the order they were created: a job waits while an older one of its lane is
    /// unfinished, a failed or abandoned one included, until that one completes or is skipped
    /// (<see cref="ISyncLaneMonitor.SkipJobAsync"/>). For deliveries that must arrive in order, such as stock movements.
    /// Other queues and other lanes are not held up. A deferred job is tried again when due instead of stepping aside.
    /// Default <c>false</c>.
    /// </summary>
    public bool Ordered { get; set; }

    /// <summary>
    /// Attempts in a row without saving a page before a job is deferred. A deferred job gets one more. A saved page starts
    /// the count again, so failures spread over a long job never add up to this. Default 17: with the default delays the
    /// sixteen waits add up to about 16 minutes, so a job rides out an outage of the API or the network that long before it
    /// is deferred. Raise it, or <see cref="RetryMaxDelay"/>, where outages last longer and a deferred job costs more.
    /// </summary>
    public int MaxAttempts { get; set; } = 17;

    /// <summary>
    /// How long a worker may stay silent before another worker takes its job over: how long a job, and its lane, wait
    /// after their process died. Renewed every third of it while the job runs, however long a page takes. Default one
    /// minute; raise it only where a worker can be silent longer than two thirds of it while alive, such as a database
    /// that often stops answering for more than half a minute.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Delay after the first failure. It doubles with every further attempt, and each job adds up to a fifth so that jobs
    /// that failed together do not try again in the same second. Default 15 seconds: most failures are a network error or
    /// an API that is down for a minute or two, and an owner's data should flow again soon after it is back.
    /// </summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Where the delay after a failure stops doubling; the fifth each job adds comes on top. Default one minute: a job that
    /// waits no longer notices soon that an outage is over, and the first job of a queue that gets an answer again wakes the
    /// others that failed in it. Raise it only for an API that is down for hours at a time and should not be asked every
    /// minute; <see cref="MaxAttempts"/> can then be lower for the same time until a job is deferred.
    /// </summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Delay after the first <see cref="JobThrottledException"/> that names no wait of its own. It doubles with every further attempt.</summary>
    public TimeSpan ThrottleBaseDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Upper bound of the delay after a <see cref="JobThrottledException"/>.</summary>
    public TimeSpan ThrottleMaxDelay { get; set; } = TimeSpan.FromMinutes(30);

    internal IReadOnlyList<JobType> Types => _types;

    internal Type? OwnerSource { get; private set; }

    /// <summary>Sets who the planner plans for. Without it only <see cref="ISyncLane.PlanAsync"/> creates jobs.</summary>
    public QueueOptions Owners<TSource>() where TSource : class, IOwnerSource
    {
        OwnerSource = typeof(TSource);
        return this;
    }

    /// <summary>
    /// Declares a type that reads everything on each run and has no window.
    /// Every owner gets one initial job, and one more per <paramref name="every"/> after that.
    /// </summary>
    /// <param name="type">The job type, written to the <c>type</c> column.</param>
    /// <param name="every">How often to refresh. Leave it out for a type that is loaded once.</param>
    /// <param name="offset">Shifts the start of each period, for example two hours for a daily job at 02:00 UTC.</param>
    public QueueOptions Snapshot<THandler>(string type, TimeSpan? every = null, TimeSpan offset = default)
        where THandler : class, IJobHandler =>
        Add<THandler>(type, new SnapshotRule(every, offset));

    /// <summary>
    /// Declares a type that reads a range of time on each run.
    /// Every owner gets its history cut into slices, newest first, and one job per <paramref name="every"/> for whatever came after.
    /// </summary>
    /// <param name="type">The job type, written to the <c>type</c> column.</param>
    /// <param name="horizon">How far back the history goes. Raising it later fills only the gap.</param>
    /// <param name="slice">The length of one slice of history. One slice is one job, so this is the largest unit of work that cannot be split.</param>
    /// <param name="every">How often to pick up what is new. Leave it out for a type that only loads history.</param>
    /// <param name="overlap">How far each new window reaches back into the previous one, to cover late arrivals.</param>
    /// <param name="offset">Shifts the start of each period.</param>
    /// <param name="verify">
    /// Look again once a day at what changed since the last look, and store it. This finds what the first reading
    /// missed, such as records an API left out of its answer for a while, or changes that showed up later than
    /// <paramref name="overlap"/> covers. It costs about one request per page of records changed that day, at least one,
    /// so never more than the type asks for already. The whole history is read again too, slowly, for what the first load
    /// missed: a job at a time, with rests that keep it to at most a fifth of the requests of the regular windows. Not for
    /// ordered queues, where a long look would hold up its lane.
    /// </param>
    /// <param name="parallel">
    /// How many slices of one owner's history may be read at once, from 1 (the default) to 100. One at a time sends one request at a
    /// time, so an API that takes 300 ms to answer gets about three a second, whatever it allows. Raise it when the
    /// API allows more, together with <see cref="Concurrency"/>, whose slots the slices use, and give the recipe a rate
    /// budget. Slices read at once can bring an old and a new copy of a record in either order, so the
    /// destination must compare versions. Not for ordered queues.
    /// </param>
    public QueueOptions Windowed<THandler>(
        string type, TimeSpan horizon, TimeSpan slice, TimeSpan? every = null, TimeSpan overlap = default, TimeSpan offset = default,
        bool verify = false, int parallel = 1)
        where THandler : class, IJobHandler =>
        Add<THandler>(type, new WindowedRule(horizon, slice, every, overlap, offset, verify, parallel));

    /// <summary>Declares a type that is never planned and only runs when enqueued by hand.</summary>
    public QueueOptions Handle<THandler>(string type) where THandler : class, IJobHandler =>
        Add<THandler>(type, null);

    internal JobType? Find(string type) => _types.FirstOrDefault(candidate => candidate.Name == type);

    /// <summary>Replaces the rule of a declared type, for settings that come from configuration.</summary>
    internal void Override(string type, PlanRule rule)
    {
        var index = _types.FindIndex(candidate => candidate.Name == type);
        _types[index] = _types[index] with { Rule = rule };
    }

    internal void Validate()
    {
        Require(Concurrency >= 1, nameof(Concurrency), "must be at least 1");
        Require(MaxAttempts >= 1, nameof(MaxAttempts), "must be at least 1");
        Require(LeaseDuration >= TimeSpan.FromSeconds(1), nameof(LeaseDuration), "must be at least one second");
        Require(RetryBaseDelay > TimeSpan.Zero && RetryMaxDelay >= RetryBaseDelay, nameof(RetryMaxDelay), "must not be lower than a positive RetryBaseDelay");
        Require(ThrottleBaseDelay > TimeSpan.Zero && ThrottleMaxDelay >= ThrottleBaseDelay, nameof(ThrottleMaxDelay), "must not be lower than a positive ThrottleBaseDelay");

        foreach (var type in _types)
        {
            type.Rule?.Validate(Name, type.Name);
            if (Ordered && type.Rule is WindowedRule { Verify: true })
                throw new SyncLaneException(SyncLaneErrors.JobTypeSettingInvalid(Name, type.Name, "verify cannot be used on an ordered queue, where a long look would hold up its lane"));
            if (Ordered && type.Rule is WindowedRule { Parallel: > 1 })
                throw new SyncLaneException(SyncLaneErrors.JobTypeSettingInvalid(Name, type.Name, "parallel cannot be used on an ordered queue, which takes an owner's jobs one after another"));
        }
    }

    private QueueOptions Add<THandler>(string type, PlanRule? rule) where THandler : class, IJobHandler
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        if (Find(type) is not null)
            throw new SyncLaneException(SyncLaneErrors.JobTypeDeclaredTwice(Name, type));

        _types.Add(new JobType(type, _types.Count, typeof(THandler), rule));
        return this;
    }

    private void Require(bool condition, string setting, string rule)
    {
        if (!condition)
            throw new SyncLaneException(SyncLaneErrors.QueueSettingInvalid(Name, setting, rule));
    }
}
