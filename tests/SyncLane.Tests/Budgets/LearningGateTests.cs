using SyncLane.Storage;
using SyncLane.Tests.Support;
using Xunit.Abstractions;

namespace SyncLane.Tests.Budgets;

/// <summary>
/// The gate for learning rates: against an API whose limit SyncLane is not told, fewer than 1% of requests are throttled and
/// throughput reaches at least 80% of the hidden limit. Each run is twenty simulated minutes of four jobs at 150 ms
/// latency, driven through the real statements with the clock passed in, so it takes seconds, not minutes.
/// </summary>
public class LearningGateTests(ITestOutputHelper output) : PostgresTest
{
    private const string Key = "shared-account";
    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(20);

    public static TheoryData<string> Scenarios => new()
    {
        "unknown limit, started at half of it",
        "declared four times too high",
        "a bucket of 40 leaking 2 a second, declared four times too high",
        "another app spends 40% of it",
        "the limit halves halfway",
        "a window of 40 a minute without headers, declared four times too high"
    };

    [PostgresTheory]
    [MemberData(nameof(Scenarios))]
    public async Task Learning_keeps_throttles_under_one_percent_and_reaches_eighty_percent_of_a_hidden_limit(string scenario)
    {
        var (server, hidden, budget) = scenario switch
        {
            "unknown limit, started at half of it" => (new BucketServer(2, 2) as IServer, 2.0, Budget(8, start: 0.125)),
            "declared four times too high" => (new BucketServer(2, 2), 2.0, Budget(8)),
            "a bucket of 40 leaking 2 a second, declared four times too high" => (new BucketServer(2, 40), 2.0, Budget(8)),
            "another app spends 40% of it" => (new BucketServer(2, 2, neighbour: 0.8), 1.2, Budget(2)),
            "the limit halves halfway" => (new BucketServer(2, 2, halveAfter: Duration / 2), 1.5, Budget(2)),
            _ => (new WindowServer(40, TimeSpan.FromMinutes(1)), 40 / 60.0, Budget(160, per: TimeSpan.FromMinutes(1)))
        };
        var store = new BudgetStore(Store.DataSource, new BudgetSql(Schema));

        var (served, throttled) = await new Simulation(store, budget, server, workers: 4, latency: TimeSpan.FromMilliseconds(150)).RunAsync(Duration);

        var throughput = served / Duration.TotalSeconds / hidden;
        var share = (double)throttled / (served + throttled);
        output.WriteLine($"{scenario}: {throughput:P1} of the hidden limit, {share:P2} throttled ({served} served, {throttled} throttled)");
        Assert.True(share < 0.01, $"{share:P2} of requests were throttled.");
        Assert.True(throughput >= 0.8, $"Throughput was {throughput:P1} of the hidden limit.");
    }

    /// <summary>
    /// The API documents 5 a second with a burst of 10 and, for five minutes, allows only 2 a second with a burst of 3,
    /// without saying so. During those minutes the budget keeps at least 80% of what the API still gives, once they are
    /// over it serves at that pace or better, and by the end of the run it is back to at least 80% of the documented
    /// limit: a recurring sync that sends a few pages every ten seconds and then catches up 60 pages at once, and a worker
    /// that never stops. The worker, whose demand outgrows any rate, is back to 80% of the documented limit within three
    /// minutes of the lower limit's end: once its rate reaches the one last refused without a refusal, the limit has risen.
    /// </summary>
    [PostgresTheory]
    [InlineData("a few pages every ten seconds, then 60 at once")]
    [InlineData("a worker that never stops")]
    public async Task After_a_temporary_lower_limit_the_budget_keeps_the_pace_the_API_still_gives(string scenario)
    {
        var windows = scenario.StartsWith("a few", StringComparison.Ordinal);
        var store = new BudgetStore(Store.DataSource, new BudgetSql(Schema));
        var budget = new BudgetDescription("shop", 5, TimeSpan.FromSeconds(1), 10);
        var lowered = (From: TimeSpan.FromMinutes(2), To: TimeSpan.FromMinutes(7));
        var demand = new Demand(store, budget, new LoweredServer(lowered.From, lowered.To), TimeSpan.FromMilliseconds(50), RateAsync);

        var result = await demand.RunAsync(TimeSpan.FromMinutes(20), windows ? 7 : null, spikeAt: TimeSpan.FromMinutes(9), spike: 60);

        var share = (double)result.Throttled / (result.Served + result.Throttled);
        output.WriteLine($"{scenario}: {share:P2} throttled, rate {result.RateAtEndOfLimit:F2} as the lower limit ends, " +
            (windows ? $"60 pages caught up in {result.SpikeServedIn.TotalSeconds:F1} s" : $"{result.ServedAfter / (13 * 60.0):F2} a second after it") +
            $", rate {result.RateAtEnd:F2} at the end, 80% of the limit {result.RecoveredIn.TotalSeconds:F0} s after the lower one");
        Assert.True(share < 0.01, $"{share:P2} of requests were throttled.");
        Assert.True(result.RateAtEndOfLimit >= 0.8 * 2, $"The budget's rate fell to {result.RateAtEndOfLimit:F2} while the API allowed 2 a second.");
        if (windows)
            Assert.True(result.SpikeServedIn <= TimeSpan.FromSeconds(60 / (0.8 * 2)), $"60 pages took {result.SpikeServedIn.TotalSeconds:F1} s.");
        else
            Assert.True(result.ServedAfter / (13 * 60.0) >= 0.8 * 2, $"After the lower limit, {result.ServedAfter / (13 * 60.0):F2} a second were served.");
        Assert.True(result.RateAtEnd >= 0.8 * 5, $"The budget's rate was {result.RateAtEnd:F2} at the end, against a limit of 5 a second.");
        if (!windows)
            Assert.True(result.RecoveredIn <= TimeSpan.FromMinutes(3), $"The rate took {result.RecoveredIn.TotalSeconds:F0} s to reach 80% of the limit again.");
    }

    private async Task<double> RateAsync()
    {
        await using var command = Store.DataSource.CreateCommand($"SELECT rate FROM {Schema}.{BudgetSql.TableName}");
        return (double)(await command.ExecuteScalarAsync())!;
    }

    private static BudgetDescription Budget(int limit, double start = 1, TimeSpan? per = null) =>
        new("shop", limit, per ?? TimeSpan.FromSeconds(1), 1, start);

    /// <summary>
    /// Jobs that send one request after another, as the engine runs them: take a token, wait for it, check that no
    /// pause voided it (as <see cref="RateBudgets.WaitAsync"/> does), send, and after a throttle wait for the pause.
    /// </summary>
    private sealed class Simulation(BudgetStore store, BudgetDescription budget, IServer server, int workers, TimeSpan latency)
    {
        private readonly PriorityQueue<Func<Task>, DateTimeOffset> _events = new();
        private DateTimeOffset _now = Noon;
        private int _served;
        private int _throttled;

        public async Task<(int Served, int Throttled)> RunAsync(TimeSpan duration)
        {
            for (var worker = 0; worker < workers; worker++)
                At(_now, TakeAsync);

            var end = Noon + duration;

            // Sequential: a simulation runs its events in the order of their time.
            while (_events.TryDequeue(out var next, out var at) && at <= end)
            {
                _now = at;
                await next();
            }

            return (_served, _throttled);
        }

        private void At(DateTimeOffset at, Func<Task> action) => _events.Enqueue(action, at);

        private async Task TakeAsync()
        {
            var token = await store.ReserveAsync(budget, Key, _now, TimeSpan.FromDays(1), CancellationToken.None);
            At(_now + token.Wait, async () =>
            {
                if (token.Wait > TimeSpan.Zero && await store.GenerationAsync(budget.Name, Key, CancellationToken.None) != token.Generation)
                {
                    await TakeAsync();
                    return;
                }

                At(_now + latency / 2, () =>
                {
                    var (ok, retryAfter) = server.Take(_now - Noon);
                    At(_now + latency / 2, () => AnsweredAsync(token, ok, retryAfter));
                    return Task.CompletedTask;
                });
            });
        }

        private async Task AnsweredAsync(Reservation token, bool ok, TimeSpan? retryAfter)
        {
            if (ok)
            {
                _served++;
                await TakeAsync();
                return;
            }

            _throttled++;
            var pause = await store.PauseAsync(
                budget, Key, token.Generation, token.Sequence, _now, retryAfter, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5), CancellationToken.None);
            At(pause.Until > _now ? pause.Until : _now, TakeAsync);
        }
    }

    /// <summary>
    /// One job at a time on one key, as a lane runs them: either a few pages every ten seconds, each sent as soon as its
    /// token is due, with a catch-up of many pages at once later; or pages without end.
    /// </summary>
    private sealed class Demand(BudgetStore store, BudgetDescription budget, LoweredServer server, TimeSpan latency, Func<Task<double>> rate)
    {
        private readonly PriorityQueue<Func<Task>, (DateTimeOffset, long)> _events = new();
        private long _order;
        private DateTimeOffset _now = Noon;
        private long _backlog;
        private bool _busy;
        private int _served;
        private int _throttled;
        private int _servedAfter;
        private double _rateAtEndOfLimit;
        private long _spikeLeft = -1;
        private DateTimeOffset _spikeStarted;
        private TimeSpan _spikeServedIn;
        private TimeSpan _recoveredIn = TimeSpan.MaxValue;

        public async Task<(int Served, int Throttled, double RateAtEndOfLimit, TimeSpan SpikeServedIn, int ServedAfter, double RateAtEnd, TimeSpan RecoveredIn)> RunAsync(
            TimeSpan duration, int? pagesPerTenSeconds, TimeSpan spikeAt, int spike)
        {
            if (pagesPerTenSeconds is { } pages)
            {
                for (var at = TimeSpan.Zero; at < duration; at += TimeSpan.FromSeconds(10))
                    At(Noon + at, () => AddAsync(pages));
                At(Noon + spikeAt, () =>
                {
                    _spikeStarted = _now;
                    _spikeLeft = _backlog + spike;
                    return AddAsync(spike);
                });
            }
            else
            {
                _backlog = long.MaxValue / 2;
                At(_now, NextAsync);
            }

            At(Noon + server.To, async () => _rateAtEndOfLimit = await rate());
            for (var at = server.To; at < duration; at += TimeSpan.FromSeconds(5))
            {
                var since = at - server.To;
                At(Noon + at, async () =>
                {
                    if (_recoveredIn == TimeSpan.MaxValue && await rate() >= 0.8 * 5)
                        _recoveredIn = since;
                });
            }

            // Sequential: a simulation runs its events in the order of their time.
            while (_events.TryDequeue(out var next, out var at) && at.Item1 <= Noon + duration)
            {
                _now = at.Item1;
                await next();
            }

            return (_served, _throttled, _rateAtEndOfLimit, _spikeServedIn, _servedAfter, await rate(), _recoveredIn);
        }

        private void At(DateTimeOffset at, Func<Task> action) => _events.Enqueue(action, (at, _order++));

        private Task AddAsync(int pages)
        {
            _backlog += pages;
            return _busy ? Task.CompletedTask : NextAsync();
        }

        private Task NextAsync()
        {
            _busy = _backlog > 0;
            return _busy ? TakeAsync() : Task.CompletedTask;
        }

        private async Task TakeAsync()
        {
            var token = await store.ReserveAsync(budget, Key, _now, TimeSpan.FromDays(1), CancellationToken.None);
            At(_now + token.Wait, async () =>
            {
                if (token.Wait > TimeSpan.Zero && await store.GenerationAsync(budget.Name, Key, CancellationToken.None) != token.Generation)
                {
                    await TakeAsync();
                    return;
                }

                At(_now + latency / 2, () =>
                {
                    var ok = server.Take(_now - Noon);
                    At(_now + latency / 2, () => AnsweredAsync(token, ok));
                    return Task.CompletedTask;
                });
            });
        }

        private async Task AnsweredAsync(Reservation token, bool ok)
        {
            if (!ok)
            {
                _throttled++;
                var pause = await store.PauseAsync(
                    budget, Key, token.Generation, token.Sequence, _now, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5), CancellationToken.None);
                At(pause.Until > _now ? pause.Until : _now, TakeAsync);
                return;
            }

            _served++;
            _backlog--;
            if (_now - Noon >= server.To + TimeSpan.FromMinutes(2))
                _servedAfter++;
            if (_spikeLeft > 0 && --_spikeLeft == 0)
                _spikeServedIn = _now - _spikeStarted;
            await NextAsync();
        }
    }

    /// <summary>5 a second with a burst of 10, except between two times: 2 a second with a burst of 3. Refuses with Retry-After: 1.</summary>
    private sealed class LoweredServer(TimeSpan from, TimeSpan to)
    {
        private double _tokens = 10;
        private TimeSpan _refilledAt;

        public TimeSpan To => to;

        public bool Take(TimeSpan at)
        {
            var (rate, size) = at >= from && at < to ? (2.0, 3.0) : (5.0, 10.0);
            _tokens = Math.Min(size, _tokens + (at - _refilledAt).TotalSeconds * rate);
            _refilledAt = at;
            if (_tokens < 1)
                return false;

            _tokens--;
            return true;
        }
    }

    private interface IServer
    {
        (bool Ok, TimeSpan? RetryAfter) Take(TimeSpan at);
    }

    /// <summary>A token bucket the client is not told about, optionally shared with another app, or halved partway.</summary>
    private sealed class BucketServer(double rate, double size, double neighbour = 0, TimeSpan? halveAfter = null) : IServer
    {
        private readonly double _size = size;
        private double _tokens = size;
        private TimeSpan _refilledAt;
        private TimeSpan _neighbourAt;

        public (bool, TimeSpan?) Take(TimeSpan at)
        {
            // Sequential: the other app's requests up to now, each at its own time. It keeps asking until it is served,
            // so it is served first, from the next refill if the bucket is empty: what is left for us is the rest.
            while (neighbour > 0 && _neighbourAt <= at)
            {
                Refill(_neighbourAt);
                _tokens--;
                _neighbourAt += TimeSpan.FromSeconds(1 / neighbour);
            }

            Refill(at);
            if (_tokens < 1)
                return (false, null);

            _tokens--;
            return (true, null);
        }

        private void Refill(TimeSpan to)
        {
            var current = to >= halveAfter ? rate / 2 : rate;
            _tokens = Math.Min(_size, _tokens + (to - _refilledAt).TotalSeconds * current);
            _refilledAt = to;
        }
    }

    /// <summary>A window that resets on the clock and says nothing about it.</summary>
    private sealed class WindowServer(int quota, TimeSpan window) : IServer
    {
        private long _window = -1;
        private int _left;

        public (bool, TimeSpan?) Take(TimeSpan at)
        {
            var current = at.Ticks / window.Ticks;
            if (current != _window)
            {
                _window = current;
                _left = quota;
            }

            if (_left <= 0)
                return (false, null);

            _left--;
            return (true, null);
        }
    }
}
