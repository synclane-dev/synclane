using Npgsql;

namespace OneYear.World;

/// <summary>
/// The world of one run: the API, the year that changes its data, and the judge. It ends when the contestant has had
/// its time to catch up, and writes the report.
/// </summary>
internal static class WorldHost
{
    public static async Task<int> RunAsync(Settings settings)
    {
        if (settings.ClientSecret.Length == 0)
        {
            Console.Error.WriteLine("CLIENT_SECRET is not set. run.sh makes one up for each run.");
            return 2;
        }

        var time = TimeProvider.System;
        var accounts = Enumerable.Range(1, settings.Accounts).Select(Settings.Account).ToList();
        var shops = accounts.Select(account => new Shop(account)).ToList();
        var tokens = new Tokens(settings, time);
        var limits = new Limits(settings, time);
        var connected = tokens.Connect(accounts);
        await using var contestant = NpgsqlDataSource.Create(settings.ContestantDatabase);
        var judge = new Judge(settings, contestant, time);
        var generator = new Generator(settings, shops, judge, time);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls(settings.ApiListen);
        var app = builder.Build();
        new ShopApi(settings, shops.ToDictionary(shop => shop.Account), tokens, limits, connected).Map(app);
        await app.StartAsync();

        Console.WriteLine($"The year starts: {settings.Days} days of {settings.DaySeconds} s, {settings.Accounts} accounts, contestant {settings.Contestant}.");
        using var stop = new CancellationTokenSource();
        var watching = judge.WatchAsync(stop.Token);
        await generator.RunAsync(time.GetUtcNow(), CancellationToken.None);

        Console.WriteLine($"The year is over. The contestant has {settings.CatchUpSeconds} s to catch up.");
        await Task.Delay(TimeSpan.FromSeconds(settings.CatchUpSeconds), time);
        await stop.CancelAsync();
        await watching;

        var truth = shops.SelectMany(shop => shop.Truth().Select(order => (Key: (shop.Account, order.Id), order.Version)))
            .ToDictionary(entry => entry.Key, entry => entry.Version);
        var verdict = Verdict.Compare(truth, await judge.ReadAllAsync(CancellationToken.None));
        var latencies = judge.Latencies;

        await using var version = contestant.CreateCommand("SHOW server_version");
        var report = new Report
        {
            Contestant = settings.Contestant,
            FinishedAt = time.GetUtcNow(),
            Settings = settings with { ClientSecret = "" },
            Machine = Report.Describe((string)(await version.ExecuteScalarAsync())!),
            Verdict = verdict,
            OrdersCreated = generator.Created,
            Changes = generator.Changed,
            ProbesFollowed = judge.Followed,
            ProbesNeverSeen = judge.Unseen,
            LateP50Seconds = Report.Percentile(latencies, 0.5),
            LateP99Seconds = Report.Percentile(latencies, 0.99),
            LateWorstSeconds = latencies.Count == 0 ? null : latencies.Max(),
            Requests = limits.Requests,
            Refused429 = limits.Refused,
            Failed503 = limits.Failed,
            PagesServed = limits.Served,
            RecordsServed = limits.Records,
            BusiestSecond = limits.BusiestSecond,
            RequestsAtOnce = limits.AtOnce,
            TokenExchanges = tokens.Exchanges,
            TokensRefused = tokens.Refused
        };

        Console.WriteLine(await report.WriteAsync(settings.ResultsDirectory, CancellationToken.None));
        await app.StopAsync();
        return verdict.Perfect ? 0 : 1;
    }
}
