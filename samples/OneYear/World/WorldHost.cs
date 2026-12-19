using System.Text.Json;
using Npgsql;

namespace OneYear.World;

/// <summary>
/// The world of one run: the API, the year that changes its data, its calendar of faults, the contestant's processes,
/// and the judge. It ends when the contestant has had its time to catch up, and writes the report.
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
        var startedAt = time.GetUtcNow();
        var name = $"{startedAt.UtcDateTime:yyyy-MM-dd-HHmm}-{settings.Contestant}";
        Directory.CreateDirectory(settings.ResultsDirectory);

        var calendar = Calendar.Make(settings);
        await File.WriteAllTextAsync(
            Path.Combine(settings.ResultsDirectory, name + "-calendar.json"), JsonSerializer.Serialize(calendar, new JsonSerializerOptions { WriteIndented = true }));

        await using var contestantDb = NpgsqlDataSource.Create(settings.ContestantDatabase);
        var judge = new Judge(settings, contestantDb, time);
        var generator = new Generator(settings, judge, time);
        var faults = new Faults(time);
        var tokens = new Tokens(settings, time);
        var limits = new Limits(settings, faults, time);
        for (var n = 1; n <= settings.Accounts; n++)
        {
            generator.Open(Settings.Account(n), n, withHistory: false);
            tokens.Connect(Settings.Account(n));
        }

        // The contestant reaches its database through the world, so the world can take it away.
        var target = new NpgsqlConnectionStringBuilder(settings.ContestantDatabase);
        await using var proxy = new DatabaseProxy(target.Host!, target.Port, settings.DatabaseProxyPort, time);
        proxy.Start();
        var behindProxy = new NpgsqlConnectionStringBuilder(settings.ContestantDatabase) { Host = "127.0.0.1", Port = proxy.Port }.ConnectionString;
        await using var contestants = new Contestants(settings, behindProxy, Path.Combine(settings.ResultsDirectory, name + ".log"), time);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls(settings.ApiListen);
        var app = builder.Build();
        new ShopApi(settings, generator.Shops, tokens, limits, faults, contestants, time).Map(app);
        await app.StartAsync();

        Console.WriteLine($"The year starts: {settings.Days} days of {settings.DaySeconds} s, {settings.Accounts} accounts, contestant {settings.Contestant}, {calendar.Count} faults.");
        contestants.Start();
        using var stop = new CancellationTokenSource();
        var watching = judge.WatchAsync(stop.Token);
        var start = time.GetUtcNow();
        var conducting = new Conductor(settings, calendar, contestants, faults, proxy, tokens, limits, generator, time).RunAsync(start, CancellationToken.None);
        await generator.RunAsync(start, CancellationToken.None);
        await conducting;

        Console.WriteLine($"The year is over. The contestant has {settings.CatchUpSeconds} s to catch up.");
        await Task.Delay(TimeSpan.FromSeconds(settings.CatchUpSeconds), time);
        await stop.CancelAsync();
        await watching;

        var truth = generator.Shops.Values.SelectMany(shop => shop.Truth().Select(order => (Key: (shop.Account, order.Id), order.Version)))
            .ToDictionary(entry => entry.Key, entry => entry.Version);
        var held = await judge.ReadAllAsync(CancellationToken.None);
        var verdict = Verdict.Compare(truth, held);
        var (all, quiet, duringFaults, away) = Report.Split(judge.Latencies, calendar, start, settings);
        var recovery = contestants.Recovery;
        var silence = limits.LongestSilence;

        await using var version = contestantDb.CreateCommand("SHOW server_version");
        var report = new Report
        {
            Contestant = settings.Contestant,
            StartedAt = startedAt,
            FinishedAt = time.GetUtcNow(),
            Settings = settings with { ClientSecret = "" },
            Machine = Report.Describe((string)(await version.ExecuteScalarAsync())!),
            Verdict = verdict,
            Groups = Groups(calendar, truth, held),
            OrdersCreated = generator.Created,
            HistoryOrders = generator.History,
            Changes = generator.Changed,
            LateChanges = generator.Shops.Values.Sum(shop => shop.LateChanges),
            ProbesFollowed = judge.Followed,
            ProbesNeverSeen = judge.Unseen,
            ProbesWhileDisconnected = away,
            LateP50Seconds = Report.Percentile(all, 0.5),
            LateP99Seconds = Report.Percentile(all, 0.99),
            LateWorstSeconds = all.Count == 0 ? null : all.Max(),
            LateP99QuietSeconds = Report.Percentile(quiet, 0.99),
            LateP99FaultSeconds = Report.Percentile(duringFaults, 0.99),
            Requests = limits.Requests,
            Refused429 = limits.Refused,
            Failed503 = limits.Failed,
            Down = limits.Down,
            Slow = limits.Slow,
            PagesServed = limits.Served,
            RecordsServed = limits.Records,
            BusiestSecond = limits.BusiestSecond,
            RequestsAtOnce = limits.AtOnce,
            LongestSilenceSeconds = silence.Seconds,
            LongestSilenceAccount = silence.Account,
            TokenExchanges = tokens.Exchanges,
            TokensRefused = tokens.Refused,
            RevokedTokensSent = tokens.RevokedSent,
            TokenUnavailable = tokens.Unavailable,
            Faults = calendar.GroupBy(happening => happening.Fault).ToDictionary(group => group.Key, group => group.Count()),
            Kills = contestants.Kills,
            Deploys = contestants.Deploys,
            UnplannedExits = contestants.UnplannedExits,
            RecoverP50Seconds = Report.Percentile(recovery, 0.5),
            RecoverWorstSeconds = recovery.Count == 0 ? null : recovery.Max()
        };

        Console.WriteLine(await report.WriteAsync(settings.ResultsDirectory, CancellationToken.None));
        await app.StopAsync();
        return verdict.Perfect ? 0 : 1;
    }

    /// <summary>The verdict for the accounts that were disconnected and came back, those connected during the year, and the rest.</summary>
    private static List<GroupVerdict> Groups(
        IReadOnlyList<Happening> calendar, Dictionary<(string Account, string Id), int> truth, List<(string Account, string Id, int Version)> held)
    {
        var away = calendar.Where(happening => happening.Fault == Fault.Disconnect).Select(happening => happening.Account!).ToHashSet();
        var added = calendar.Where(happening => happening.Fault == Fault.NewAccount).Select(happening => happening.Account!).ToHashSet();
        var all = truth.Keys.Select(key => key.Account).Concat(held.Select(row => row.Account)).ToHashSet();
        var groups = new List<GroupVerdict>();
        Add("Connected all year", all.Where(account => !away.Contains(account) && !added.Contains(account)).ToHashSet());
        Add("Disconnected and connected again", away);
        Add("Connected during the year, with history", added);
        return groups;

        void Add(string name, HashSet<string> accounts)
        {
            if (accounts.Count == 0)
                return;

            var verdict = Verdict.Compare(
                truth.Where(pair => accounts.Contains(pair.Key.Account)).ToDictionary(pair => pair.Key, pair => pair.Value),
                held.Where(row => accounts.Contains(row.Account)));
            groups.Add(new GroupVerdict(name, accounts.Count, verdict));
        }
    }
}
