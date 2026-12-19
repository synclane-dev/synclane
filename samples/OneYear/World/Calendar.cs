using System.Text.Json.Serialization;

namespace OneYear.World;

/// <summary>What befalls a contestant during the year.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Fault>))]
internal enum Fault
{
    /// <summary>The contestant's process is killed without warning, and started again a few seconds later.</summary>
    Kill,

    /// <summary>A new copy starts; for a while both run; then the old one is asked to stop.</summary>
    Deploy,

    /// <summary>The contestant's database cannot be reached: open connections break and new ones are refused.</summary>
    DatabaseDown,

    /// <summary>The API answers 502, or every other time drops the connection.</summary>
    ApiDown,

    /// <summary>The API holds every account to a lower limit than it publishes.</summary>
    HiddenLimit,

    /// <summary>The token endpoint answers 503 without rotating anything.</summary>
    TokenDown,

    /// <summary>An account's owner disconnects it: its tokens stop working. It is connected again, with a new token, at the end.</summary>
    Disconnect,

    /// <summary>A new account is connected, with the orders of the days before.</summary>
    NewAccount
}

/// <summary>One fault: when it starts, counted from the start of the year, how long it lasts, and the account it is about.</summary>
internal sealed record Happening(Fault Fault, double AtSeconds, double Seconds, string? Account);

/// <summary>
/// The faults of the year, made from the seed before the year starts, so every contestant meets the same ones at the
/// same moments. A shorter run gets its share of each, and at least one.
/// </summary>
internal static class Calendar
{
    public static IReadOnlyList<Happening> Make(Settings settings)
    {
        if (!settings.Faults)
            return [];

        var random = new Random(settings.Seed + 1);
        var year = settings.Year.TotalSeconds;
        var day = settings.DaySeconds;
        var happenings = new List<Happening>();

        Add(Fault.Kill, settings.Kills, _ => 0);
        Add(Fault.Deploy, settings.Deploys, _ => settings.DeployOverlapSeconds);
        Add(Fault.DatabaseDown, settings.DatabaseOutages, _ => settings.DatabaseOutageSeconds);
        Add(Fault.ApiDown, settings.ApiOutages, _ => settings.ApiOutageSeconds);
        Add(Fault.HiddenLimit, settings.HiddenLimits, _ => settings.HiddenLimitSeconds);
        Add(Fault.TokenDown, settings.TokenOutages, _ => settings.TokenOutageSeconds);

        var disconnected = Enumerable.Range(1, settings.Accounts).OrderBy(_ => random.Next()).Take(Scaled(settings.Disconnects)).Order().ToList();
        foreach (var account in disconnected)
        {
            var seconds = Math.Min(random.Next(1, 11) * day, year / 4);
            happenings.Add(new Happening(Fault.Disconnect, Start(seconds), seconds, Settings.Account(account)));
        }

        for (var n = 1; n <= Scaled(settings.NewAccounts); n++)
            happenings.Add(new Happening(Fault.NewAccount, Start(0), 0, Settings.Account(settings.Accounts + n)));

        return [.. happenings.OrderBy(happening => happening.AtSeconds)];

        void Add(Fault fault, int perYear, Func<int, double> seconds)
        {
            for (var n = 0; n < Scaled(perYear); n++)
            {
                var lasts = seconds(n);
                happenings.Add(new Happening(fault, Start(lasts), lasts, null));
            }
        }

        int Scaled(int perYear) => perYear <= 0 ? 0 : Math.Max(1, (int)Math.Round(perYear * (double)settings.Days / 365));

        // Nothing in the first day, and everything over a day before the year ends, so the contestant can show it recovered.
        double Start(double lasts) => day + random.NextDouble() * Math.Max(0, year - lasts - 2 * day);
    }
}
