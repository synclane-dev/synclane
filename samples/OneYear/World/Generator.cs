namespace OneYear.World;

/// <summary>
/// Makes the year happen: new orders and changes to existing ones, spread evenly over its days. Each account has a
/// random sequence of its own from the seed, so every run makes the same orders and changes in the same order; only
/// their times differ.
/// </summary>
internal sealed class Generator(Settings settings, IReadOnlyList<Shop> shops, Judge judge, TimeProvider time)
{
    public long Created;
    public long Changed;

    public async Task RunAsync(DateTimeOffset start, CancellationToken cancellationToken)
    {
        var randoms = shops.Select((_, index) => new Random(settings.Seed * 1000 + index)).ToArray();
        var made = new long[shops.Count];
        var changed = new long[shops.Count];
        var orders = (double)settings.Days * settings.OrdersPerDay;
        var day = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50), time);

        // Sequential: a timer loop; each tick catches up with the share of the year that has passed.
        while (true)
        {
            var share = Math.Min(1, (time.GetUtcNow() - start) / settings.Year);
            for (var index = 0; index < shops.Count; index++)
            {
                var shop = shops[index];
                var newTarget = (long)(share * orders);
                var changeTarget = (long)(share * orders * settings.ChangeShare);
                while (made[index] < newTarget || changed[index] < changeTarget)
                {
                    var add = made[index] < newTarget && (changed[index] >= changeTarget || changed[index] >= made[index] * settings.ChangeShare);
                    var order = add ? shop.Add(time.GetUtcNow(), randoms[index]) : shop.Change(time.GetUtcNow(), randoms[index], 2 * settings.OrdersPerDay);
                    if (add)
                        made[index]++;
                    else
                        changed[index]++;
                    if (order is not null)
                        judge.Follow(shop.Account, order);
                }
            }

            Created = made.Sum();
            Changed = changed.Sum();
            var today = (int)(share * settings.Days);
            if (today / 30 > day / 30 || share >= 1)
                Console.WriteLine($"Day {today} of {settings.Days}: {Created} orders made, {Changed} changes.");
            day = today;

            if (share >= 1)
                return;
            await timer.WaitForNextTickAsync(cancellationToken);
        }
    }
}
