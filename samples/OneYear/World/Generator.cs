using System.Collections.Concurrent;

namespace OneYear.World;

/// <summary>
/// Makes the year happen: new orders and changes to existing ones, spread evenly over its days. Each account has a
/// random sequence of its own from the seed, so every run makes the same orders and changes in the same order; only
/// their times differ. An account connected during the year joins with its history and from then on gets its share.
/// </summary>
internal sealed class Generator(Settings settings, Judge? judge, TimeProvider time)
{
    private readonly ConcurrentDictionary<string, Shop> _shops = new();
    private readonly ConcurrentQueue<Account> _joining = new();
    private DateTimeOffset _start;

    public long Created;
    public long Changed;
    public long History;

    /// <summary>Every account the API knows, by name.</summary>
    public IReadOnlyDictionary<string, Shop> Shops => _shops;

    public Shop Open(string account, int number, bool withHistory)
    {
        var shop = new Shop(account);
        var random = new Random(settings.Seed * 1000 + number);
        if (withHistory)
        {
            var now = time.GetUtcNow();
            var count = settings.HistoryDays * settings.OrdersPerDay;
            shop.AddHistory(now - TimeSpan.FromSeconds(settings.HistoryDays * settings.DaySeconds), now, count, random);
            Interlocked.Add(ref History, count);
        }

        _shops[account] = shop;
        _joining.Enqueue(new Account(shop, random, _start == default ? 0 : Share(time.GetUtcNow())));
        return shop;
    }

    public async Task RunAsync(DateTimeOffset start, CancellationToken cancellationToken)
    {
        _start = start;
        var accounts = new List<Account>();
        var orders = (double)settings.Days * settings.OrdersPerDay;
        var day = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50), time);

        // Sequential: a timer loop; each tick catches up with the share of the year that has passed.
        while (true)
        {
            while (_joining.TryDequeue(out var joined))
                accounts.Add(joined);

            var share = Share(time.GetUtcNow());
            foreach (var account in accounts)
            {
                var own = Math.Max(0, share - account.Joined);
                var newTarget = (long)(own * orders);
                var changeTarget = (long)(own * orders * settings.ChangeShare);
                while (account.Made < newTarget || account.Changed < changeTarget)
                {
                    var add = account.Made < newTarget && (account.Changed >= changeTarget || account.Changed >= account.Made * settings.ChangeShare);
                    var order = add
                        ? account.Shop.Add(time.GetUtcNow(), account.Random)
                        : account.Shop.Change(time.GetUtcNow(), account.Random, 2 * settings.OrdersPerDay, settings.Faults ? settings.LateShare : 0, settings.LateSeconds);
                    if (add)
                        account.Made++;
                    else
                        account.Changed++;
                    if (order is not null)
                        judge?.Follow(account.Shop.Account, order);
                }
            }

            Created = accounts.Sum(account => account.Made);
            Changed = accounts.Sum(account => account.Changed);
            var today = (int)(share * settings.Days);
            if (today / 30 > day / 30 || share >= 1)
                Console.WriteLine($"Day {today} of {settings.Days}: {Created} orders made, {Changed} changes.");
            day = today;

            if (share >= 1)
                return;
            await timer.WaitForNextTickAsync(cancellationToken);
        }
    }

    private double Share(DateTimeOffset now) => Math.Min(1, (now - _start) / settings.Year);

    private sealed class Account(Shop shop, Random random, double joined)
    {
        public Shop Shop { get; } = shop;
        public Random Random { get; } = random;
        public double Joined { get; } = joined;
        public long Made;
        public long Changed;
    }
}
