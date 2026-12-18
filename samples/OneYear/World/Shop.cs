namespace OneYear.World;

/// <summary>An order as the API returns it. Every change raises <see cref="Version"/> and moves <see cref="UpdatedAt"/>.</summary>
internal sealed record Order(
    string Id, int Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string Status, decimal Total, int ItemsCount);

/// <summary>
/// One account's orders: the truth the contestants are scored against. Orders are found by when they last changed, as
/// the API pages them, so an order that changes while a client pages moves to a later page, as on most real APIs.
/// </summary>
internal sealed class Shop(string account)
{
    private static readonly string[] Flow = ["pending", "paid", "shipped", "delivered"];

    private readonly Lock _gate = new();
    private readonly List<Order> _orders = [];
    private readonly SortedSet<(long Ticks, int Index)> _byChange = [];
    private long _lastTicks;

    public string Account { get; } = account;

    public int Count
    {
        get
        {
            lock (_gate)
                return _orders.Count;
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

    /// <summary>Changes one existing order: most often a recent one, as orders change most in their first days.</summary>
    public Order? Change(DateTimeOffset now, Random random, int recent)
    {
        lock (_gate)
        {
            if (_orders.Count == 0)
                return null;

            var index = random.NextDouble() < 0.8
                ? Math.Max(0, _orders.Count - 1 - random.Next(Math.Min(recent, _orders.Count)))
                : random.Next(_orders.Count);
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

            _byChange.Remove((old.UpdatedAt.UtcTicks, index));
            _byChange.Add((at.UtcTicks, index));
            _orders[index] = changed;
            return changed;
        }
    }

    /// <summary>Orders changed at or after <paramref name="from"/> and before <paramref name="to"/>, oldest change first.</summary>
    public (List<Order> Orders, bool More) Find(DateTimeOffset? from, DateTimeOffset? to, int page, int limit)
    {
        lock (_gate)
        {
            var low = (from?.UtcTicks ?? long.MinValue, int.MinValue);
            var high = ((to?.UtcTicks ?? long.MaxValue) - 1, int.MaxValue);
            if (low.CompareTo(high) > 0)
                return ([], false);

            var found = _byChange.GetViewBetween(low, high).Skip((page - 1) * limit).Take(limit + 1).Select(entry => _orders[entry.Index]).ToList();
            var more = found.Count > limit;
            return (more ? found[..limit] : found, more);
        }
    }

    public List<(string Id, int Version)> Truth()
    {
        lock (_gate)
            return _orders.Select(order => (order.Id, order.Version)).ToList();
    }

    /// <summary>Times only ever move forward within an account, so no two changes of one account share one.</summary>
    private DateTimeOffset Next(DateTimeOffset now)
    {
        _lastTicks = Math.Max(now.UtcTicks, _lastTicks + 1);
        return new DateTimeOffset(_lastTicks, TimeSpan.Zero);
    }
}
