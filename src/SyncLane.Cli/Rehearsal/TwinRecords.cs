namespace SyncLane.Cli.Rehearsal;

/// <summary>A record of the twin. Every change raises <see cref="Version"/> and moves <see cref="ChangedAt"/>.</summary>
internal sealed record TwinRecord(int Index, int Version, DateTimeOffset ChangedAt)
{
    public string Id => $"r{Index + 1}";
}

/// <summary>
/// The twin's records: the truth a rehearsal is judged by, and the list an API would show of them. The list is found and
/// sorted by when a record last changed, so a record that changes while a client pages moves to its end and the ones
/// behind it move up. A change may reach the list late: until then the list shows the record as it was, or not at all
/// if it is new, and then with the time the change was made, which is by then in the past.
/// </summary>
internal sealed class TwinRecords
{
    /// <summary>Records change most in their first days, so most changes go to one of the newest this many.</summary>
    private const int Recent = 1300;
    private const double RecentShare = 0.8;

    private readonly List<TwinRecord> _records = [];
    private readonly SortedSet<(long Ticks, int Index)> _list = [];
    private readonly HashSet<long> _times = [];
    private readonly Dictionary<int, (TwinRecord? Shown, DateTimeOffset Visible)> _late = [];

    /// <summary>Records a hazard has struck. They change no more: a later change would be read, and hide what the hazard did.</summary>
    private readonly HashSet<int> _struck = [];

    private readonly HashSet<int> _deleted = [];
    private readonly Dictionary<int, DateTimeOffset> _absent = [];

    /// <summary>The records the API has: all that were made, less the deleted ones.</summary>
    public IReadOnlyList<TwinRecord> Truth => _deleted.Count == 0 ? _records : [.. _records.Where(record => !_deleted.Contains(record.Index))];

    /// <summary>The ids of the records that were deleted.</summary>
    public HashSet<string> Deleted => [.. _deleted.Select(index => _records[index].Id)];

    public int Changes { get; private set; }

    public void Add(DateTimeOffset at)
    {
        var record = new TwinRecord(_records.Count, 1, Free(at));
        _records.Add(record);
        _list.Add((record.ChangedAt.UtcTicks, record.Index));
    }

    /// <summary>A record is made that the list shows only at <paramref name="visible"/>.</summary>
    public void AddLate(DateTimeOffset at, DateTimeOffset visible)
    {
        var record = new TwinRecord(_records.Count, 1, Free(at));
        _records.Add(record);
        _struck.Add(record.Index);
        _late[record.Index] = (null, visible);
    }

    /// <summary>One record that can change, most often a recent one.</summary>
    public TwinRecord? Any(Random random) => Any(random, DateTimeOffset.MaxValue);

    /// <summary>Changes one record that had not changed since <paramref name="before"/>, and the list shows it only at <paramref name="visible"/>.</summary>
    public bool ChangeLate(DateTimeOffset at, DateTimeOffset visible, DateTimeOffset before, Random random)
    {
        if (Any(random, before) is not { } old)
            return false;

        _records[old.Index] = old with { Version = old.Version + 1, ChangedAt = Free(at) };
        _struck.Add(old.Index);
        _late[old.Index] = (old, visible);
        Changes++;
        return true;
    }

    /// <summary>Changes the record at once, unless a hazard has struck it before or it changed meanwhile.</summary>
    public bool Change(TwinRecord record, DateTimeOffset at)
    {
        if (_struck.Contains(record.Index) || _late.ContainsKey(record.Index) || _records[record.Index] != record)
            return false;

        var changed = record with { Version = record.Version + 1, ChangedAt = Free(at) };
        _records[record.Index] = changed;
        Move(record, changed);
        Changes++;
        return true;
    }

    /// <summary>Deletes the record for good.</summary>
    public void Delete(TwinRecord record)
    {
        _struck.Add(record.Index);
        _deleted.Add(record.Index);
        _list.Remove((record.ChangedAt.UtcTicks, record.Index));
    }

    /// <summary>The list does not show the record until <paramref name="back"/>, though it is there.</summary>
    public void Hide(TwinRecord record, DateTimeOffset back)
    {
        _struck.Add(record.Index);
        _absent.Add(record.Index, back);
        _list.Remove((record.ChangedAt.UtcTicks, record.Index));
    }

    /// <summary>Marks the record as struck; <c>false</c> when a hazard has struck it before.</summary>
    public bool Strike(TwinRecord record) => _struck.Add(record.Index);

    public bool IsStruck(TwinRecord record) => _struck.Contains(record.Index);

    /// <summary>The records the list shows at <paramref name="now"/> as changed in the window, oldest change first.</summary>
    public List<TwinRecord> Find(DateTimeOffset from, DateTimeOffset to, int skip, int take, DateTimeOffset now)
    {
        foreach (var index in _late.Where(entry => entry.Value.Visible <= now).Select(entry => entry.Key).ToList())
        {
            _late.Remove(index, out var late);
            Move(late.Shown, _records[index]);
        }

        foreach (var index in _absent.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToList())
        {
            _absent.Remove(index);
            Move(null, _records[index]);
        }

        return from >= to
            ? []
            : [.. _list.GetViewBetween((from.UtcTicks, int.MinValue), (to.UtcTicks - 1, int.MaxValue)).Skip(skip).Take(take)
                .Select(entry => _late.TryGetValue(entry.Index, out var late) ? late.Shown! : _records[entry.Index])];
    }

    private TwinRecord? Any(Random random, DateTimeOffset before)
    {
        // A few tries: near the end of a long world, many of the recent records have been struck.
        for (var tries = 0; tries < 20; tries++)
        {
            var record = _records[random.NextDouble() < RecentShare
                ? _records.Count - 1 - random.Next(Math.Min(Recent, _records.Count))
                : random.Next(_records.Count)];
            if (!_struck.Contains(record.Index) && !_late.ContainsKey(record.Index) && record.ChangedAt < before)
                return record;
        }

        return null;
    }

    private void Move(TwinRecord? from, TwinRecord to)
    {
        if (from is not null)
            _list.Remove((from.ChangedAt.UtcTicks, from.Index));

        _list.Add((to.ChangedAt.UtcTicks, to.Index));
    }

    /// <summary>The first time from <paramref name="at"/> on that no change has: a cursor goes on after a time.</summary>
    private DateTimeOffset Free(DateTimeOffset at)
    {
        var ticks = at.UtcTicks;
        while (!_times.Add(ticks))
            ticks++;

        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }
}
