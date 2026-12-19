namespace OneYear.World;

/// <summary>An order as the API returns it. Every change raises <see cref="Version"/> and moves <see cref="UpdatedAt"/>.</summary>
internal sealed record Order(
    string Id, int Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string Status, decimal Total, int ItemsCount);

/// <summary>
/// One account's orders: the truth the contestants are scored against. Orders are found by when they last changed, as
/// the API pages them, so an order that changes while a client pages moves to a later page, as on most real APIs. A
/// few changes reach the list late: until then the list shows the order as it was, and when they appear they carry
/// the time they were made, which is by then in the past.
/// </summary>
internal sealed class Shop(string account)
{
    private static readonly string[] Flow = ["pending", "paid", "shipped", "delivered"];

    private readonly Lock _gate = new();
    private readonly List<Order> _orders = [];
    private readonly SortedSet<(long Ticks, int Index)> _byChange = [];
    private readonly Dictionary<int, (Order Shown, DateTimeOffset Visible)> _late = [];
    private long _lastTicks;

    public string Account { get; } = account;

    public long LateChanges { get; private set; }

    public int Count
    {
        get
        {
            lock (_gate)
                return _orders.Count;
        }
    }

    /// <summary>The orders of an account that existed before it was connected, spread evenly over that time.</summary>
    public void AddHistory(DateTimeOffset from, DateTimeOffset to, int count, Random random)
    {
        lock (_gate)
        {
            for (var n = 0; n < count; n++)
            {
                var at = Next(from + (to - from) * n / count);
                var version = random.Next(1, Flow.Length + 1);
                var order = new Order($"o{_orders.Count + 1}", version, at, at, Flow[version - 1], Math.Round((decimal)(random.NextDouble() * 500 + 5), 2), random.Next(1, 8));
                _orders.Add(order);
                _byChange.Add((at.UtcTicks, _orders.Count - 1));
            }
        }
    }

    public Order Add(DateTimeOffset now, Random random)
    {
        lock (_gate)
        {
            var at = Next(now);
            var order = new Order($"o{_orders.Count + 1}", 1, at, at, Flow[0], Math.Round((decimal)(random.NextDouble() * 500 + 5), 2), random.Next(1, 8));
            _orders.Add(order);
            _byChange.Add((at.UtcTicks, _orders.Count - 1));
            return order;
        }
    }

    /// <summary>
    /// Changes one existing order: most often a recent one, as orders change most in their first days. A share of the
    /// changes reaches the list only up to <paramref name="lateSeconds"/> later.
    /// </summary>
    public Order? Change(DateTimeOffset now, Random random, int recent, double lateShare, double lateSeconds)
    {
        lock (_gate)
        {
            if (_orders.Count == 0)
                return null;

            var index = random.NextDouble() < 0.8
                ? Math.Max(0, _orders.Count - 1 - random.Next(Math.Min(recent, _orders.Count)))
                : random.Next(_orders.Count);
            var late = random.NextDouble() < lateShare ? TimeSpan.FromSeconds(random.NextDouble() * lateSeconds) : TimeSpan.Zero;

            // A change that is still on its way shows up before the next one is made.
            if (_late.ContainsKey(index))
                Reveal(index);

            var old = _orders[index];
            var at = Next(now);
            var position = Array.IndexOf(Flow, old.Status);
            var status = random.NextDouble() < 0.05 ? "cancelled" : position >= 0 && position < Flow.Length - 1 ? Flow[position + 1] : old.Status;
            var changed = old with
            {
                Version = old.Version + 1,
                UpdatedAt = at,
                Status = status,
                Total = status == old.Status ? Math.Round(old.Total + (decimal)(random.NextDouble() * 20 - 10), 2) : old.Total
            };

            _orders[index] = changed;
            if (late > TimeSpan.Zero)
            {
                _late[index] = (old, at + late);
                LateChanges++;
            }
            else
            {
                _byChange.Remove((old.UpdatedAt.UtcTicks, index));
                _byChange.Add((at.UtcTicks, index));
            }

            return changed;
        }
    }

    /// <summary>Orders changed at or after <paramref name="from"/> and before <paramref name="to"/>, oldest change first, as the list shows them now.</summary>
    public (List<Order> Orders, bool More) Find(DateTimeOffset? from, DateTimeOffset? to, int page, int limit, DateTimeOffset now)
    {
        lock (_gate)
        {
            RevealDue(now);
            var low = (from?.UtcTicks ?? long.MinValue, int.MinValue);
            var high = ((to?.UtcTicks ?? long.MaxValue) - 1, int.MaxValue);
            if (low.CompareTo(high) > 0)
                return ([], false);

            var found = _byChange.GetViewBetween(low, high).Skip((page - 1) * limit).Take(limit + 1)
                .Select(entry => _late.TryGetValue(entry.Index, out var late) ? late.Shown : _orders[entry.Index]).ToList();
            var more = found.Count > limit;
            return (more ? found[..limit] : found, more);
        }
    }

    public List<(string Id, int Version)> Truth()
    {
        lock (_gate)
            return _orders.Select(order => (order.Id, order.Version)).ToList();
    }

    private void RevealDue(DateTimeOffset now)
    {
        if (_late.Count == 0)
            return;

        foreach (var index in _late.Where(entry => entry.Value.Visible <= now).Select(entry => entry.Key).ToList())
            Reveal(index);
    }

    /// <summary>The list stops showing the order as it was and shows it as it is, at the time of its change.</summary>
    private void Reveal(int index)
    {
        var (shown, _) = _late[index];
        _late.Remove(index);
        _byChange.Remove((shown.UpdatedAt.UtcTicks, index));
        _byChange.Add((_orders[index].UpdatedAt.UtcTicks, index));
    }

    /// <summary>Times only ever move forward within an account, so no two changes of one account share one.</summary>
    private DateTimeOffset Next(DateTimeOffset now)
    {
        _lastTicks = Math.Max(now.UtcTicks, _lastTicks + 1);
        return new DateTimeOffset(_lastTicks, TimeSpan.Zero);
    }
}
