using Npgsql;

namespace OneYear.World;

/// <summary>
/// Follows a share of the changes into the contestant's database to see how late they arrive, and at the end reads
/// everything the contestant holds. It reads only the view <c>oneyear_orders</c>, never the contestant's own tables.
/// </summary>
internal sealed class Judge(Settings settings, NpgsqlDataSource contestant, TimeProvider time)
{
    private readonly Random _random = new(settings.Seed);
    private readonly Lock _gate = new();
    private readonly List<Probe> _pending = [];
    private readonly List<double> _latencies = [];
    private bool _warned;

    public int Followed;

    public int Unseen
    {
        get
        {
            lock (_gate)
                return _pending.Count;
        }
    }

    public IReadOnlyList<double> Latencies
    {
        get
        {
            lock (_gate)
                return [.. _latencies];
        }
    }

    /// <summary>Called by the generator only, so the random sequence stays the same from run to run.</summary>
    public void Follow(string account, Order order)
    {
        if (_random.NextDouble() >= settings.ProbeShare)
            return;

        lock (_gate)
        {
            _pending.Add(new Probe(account, order.Id, order.Version, order.UpdatedAt));
            Followed++;
        }
    }

    public async Task WatchAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.ProbeSeconds), time);

        // Sequential: a polling loop.
        while (await Wait(timer, cancellationToken))
        {
            List<Probe> pending;
            lock (_gate)
                pending = [.. _pending];
            if (pending.Count == 0)
                continue;

            try
            {
                var seen = await VersionsAsync(pending, cancellationToken);
                var now = time.GetUtcNow();
                lock (_gate)
                {
                    foreach (var probe in pending.Where(probe => seen.TryGetValue((probe.Account, probe.Id), out var version) && version >= probe.Version))
                    {
                        _pending.Remove(probe);
                        _latencies.Add((now - probe.ChangedAt).TotalSeconds);
                    }
                }
            }
            catch (Exception exception) when (exception is NpgsqlException or PostgresException && !cancellationToken.IsCancellationRequested)
            {
                if (!_warned)
                    Console.WriteLine($"The judge cannot read oneyear_orders yet ({exception.GetType().Name}); it keeps trying.");
                _warned = true;
            }
        }
    }

    /// <summary>Everything the contestant holds, row by row as it holds it: a key twice is two rows.</summary>
    public async Task<List<(string Account, string Id, int Version)>> ReadAllAsync(CancellationToken cancellationToken)
    {
        await using var command = contestant.CreateCommand("SELECT account, id, version FROM oneyear_orders");
        command.CommandTimeout = 600;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<(string, string, int)>();

        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        return rows;
    }

    private async Task<Dictionary<(string, string), int>> VersionsAsync(List<Probe> probes, CancellationToken cancellationToken)
    {
        await using var command = contestant.CreateCommand(
            """
            SELECT o.account, o.id, max(o.version)
            FROM oneyear_orders AS o
            JOIN unnest(@accounts, @ids) AS p(account, id) ON o.account = p.account AND o.id = p.id
            GROUP BY o.account, o.id
            """);
        command.Parameters.AddWithValue("accounts", probes.Select(probe => probe.Account).ToArray());
        command.Parameters.AddWithValue("ids", probes.Select(probe => probe.Id).ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var versions = new Dictionary<(string, string), int>();

        // Sequential: reading rows of one data reader.
        while (await reader.ReadAsync(cancellationToken))
            versions[(reader.GetString(0), reader.GetString(1))] = reader.GetInt32(2);
        return versions;
    }

    private static async Task<bool> Wait(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private sealed record Probe(string Account, string Id, int Version, DateTimeOffset ChangedAt);
}
