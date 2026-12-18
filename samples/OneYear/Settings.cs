using System.Globalization;

namespace OneYear;

/// <summary>
/// Everything a run can change, read from the environment so that one image serves the world and the contestants.
/// The defaults are the published year.
/// </summary>
internal sealed record Settings
{
    /// <summary>The days of the year, and how long one lasts in real time: the year counts what happens, not the calendar.</summary>
    public int Days { get; init; } = Int("DAYS", 365);

    public double DaySeconds { get; init; } = Double("DAY_SECONDS", 20);

    /// <summary>Connected accounts, named <c>acct-01</c> and on.</summary>
    public int Accounts { get; init; } = Int("ACCOUNTS", 20);

    /// <summary>New orders per account and day, and changes to existing ones as a share of that.</summary>
    public int OrdersPerDay { get; init; } = Int("ORDERS_PER_DAY", 200);

    public double ChangeShare { get; init; } = Double("CHANGE_SHARE", 0.3);

    /// <summary>The published limit per account: requests a second, and how many may come at once.</summary>
    public int Limit { get; init; } = Int("LIMIT", 5);

    public int Burst { get; init; } = Int("BURST", 10);

    /// <summary>The share of requests that fail with a 503 for no reason the client can know.</summary>
    public double FailureRate { get; init; } = Double("FAILURE_RATE", 0.01);

    /// <summary>How long an access token lives.</summary>
    public int TokenSeconds { get; init; } = Int("TOKEN_SECONDS", 120);

    /// <summary>How often every contestant is told to fetch what changed: the same for all.</summary>
    public int PollSeconds { get; init; } = Int("POLL_SECONDS", 10);

    /// <summary>
    /// How far back SyncLane starts each window before the last one ended. By default as long as the period, as the
    /// integration guide says for an API that pages by number. Published with the results.
    /// </summary>
    public int OverlapSeconds { get; init; } = Int("OVERLAP_SECONDS", Int("POLL_SECONDS", 10));

    /// <summary>How long contestants get to catch up once the year is over, before they are scored.</summary>
    public int CatchUpSeconds { get; init; } = Int("CATCH_UP_SECONDS", 180);

    /// <summary>The share of changes the judge follows to measure how late they arrive, and how often it looks.</summary>
    public double ProbeShare { get; init; } = Double("PROBE_SHARE", 0.01);

    public int ProbeSeconds { get; init; } = Int("PROBE_SECONDS", 5);

    /// <summary>Makes every run change the same orders in the same order.</summary>
    public int Seed { get; init; } = Int("SEED", 2026);

    public string ApiUrl { get; init; } = Text("API_URL", "http://world:8080");

    public string ApiListen { get; init; } = Text("API_LISTEN", "http://0.0.0.0:8080");

    /// <summary>The client every contestant signs in as. The run script makes up the secret for each run.</summary>
    public string ClientId { get; init; } = Text("CLIENT_ID", "one-year-test");

    public string ClientSecret { get; init; } = Text("CLIENT_SECRET", "");

    /// <summary>The contestant's own database, where the judge reads <c>oneyear_orders</c>.</summary>
    public string ContestantDatabase { get; init; } = Text("CONTESTANT_DB", "Host=postgres;Username=postgres;Database=contestant");

    public string Contestant { get; init; } = Text("CONTESTANT", "synclane");

    public string ResultsDirectory { get; init; } = Text("RESULTS_DIR", "/results");

    public TimeSpan Year => TimeSpan.FromSeconds(Days * DaySeconds);

    public static string Account(int n) => $"acct-{n:D2}";

    private static int Int(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static double Double(string name, double fallback) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static string Text(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;
}
