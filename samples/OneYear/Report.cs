using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OneYear.World;

namespace OneYear;

/// <summary>The verdict for one group of accounts.</summary>
internal sealed record GroupVerdict(string Group, int Accounts, Verdict Verdict);

/// <summary>One contestant's year, written as JSON for tools and as a Markdown table for people.</summary>
internal sealed record Report
{
    public required string Contestant { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset FinishedAt { get; init; }
    public required Settings Settings { get; init; }
    public required string Machine { get; init; }
    public required Verdict Verdict { get; init; }
    public required IReadOnlyList<GroupVerdict> Groups { get; init; }
    public required long OrdersCreated { get; init; }
    public required long HistoryOrders { get; init; }
    public required long Changes { get; init; }
    public required long LateChanges { get; init; }
    public required int ProbesFollowed { get; init; }
    public required int ProbesNeverSeen { get; init; }
    public required int ProbesWhileDisconnected { get; init; }
    public required double? LateP50Seconds { get; init; }
    public required double? LateP99Seconds { get; init; }
    public required double? LateWorstSeconds { get; init; }
    public required double? LateP99QuietSeconds { get; init; }
    public required double? LateP99FaultSeconds { get; init; }
    public required long Requests { get; init; }
    public required long Refused429 { get; init; }
    public required long Failed503 { get; init; }
    public required long Down { get; init; }
    public required long Slow { get; init; }
    public required long PagesServed { get; init; }
    public required long RecordsServed { get; init; }
    public required int BusiestSecond { get; init; }
    public required long RequestsAtOnce { get; init; }
    public required double LongestSilenceSeconds { get; init; }
    public required string? LongestSilenceAccount { get; init; }
    public required long TokenExchanges { get; init; }
    public required long TokensRefused { get; init; }
    public required long RevokedTokensSent { get; init; }
    public required long TokenUnavailable { get; init; }
    public required IReadOnlyDictionary<Fault, int> Faults { get; init; }
    public required int Kills { get; init; }
    public required int Deploys { get; init; }
    public required int UnplannedExits { get; init; }
    public required double? RecoverP50Seconds { get; init; }
    public required double? RecoverWorstSeconds { get; init; }

    public string Name => $"{StartedAt.UtcDateTime:yyyy-MM-dd-HHmm}-{Contestant}";

    public static string Describe(string databaseVersion) =>
        $"{Environment.ProcessorCount} cores, {RuntimeInformation.OSDescription.Trim()}, {RuntimeInformation.FrameworkDescription}, PostgreSQL {databaseVersion}";

    public static double? Percentile(IReadOnlyList<double> values, double share)
    {
        if (values.Count == 0)
            return null;

        var sorted = values.Order().ToList();
        return sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(share * sorted.Count) - 1)];
    }

    /// <summary>
    /// Splits the followed changes: made while their account was disconnected (left out: no contestant can fetch
    /// them then), made during a fault or in the minute after it, and the rest.
    /// </summary>
    public static (List<double> All, List<double> Quiet, List<double> Fault, int Away) Split(
        IReadOnlyList<(string Account, DateTimeOffset ChangedAt, double Seconds)> latencies, IReadOnlyList<Happening> calendar, DateTimeOffset start, Settings settings)
    {
        var after = TimeSpan.FromSeconds(60);
        var away = calendar.Where(happening => happening.Fault == Fault.Disconnect)
            .Select(happening => (happening.Account, From: start.AddSeconds(happening.AtSeconds), To: start.AddSeconds(happening.AtSeconds + happening.Seconds))).ToList();
        var faults = calendar.Where(happening => happening.Fault is not (Fault.Disconnect or Fault.NewAccount))
            .Select(happening => (From: start.AddSeconds(happening.AtSeconds), To: start.AddSeconds(happening.AtSeconds + happening.Seconds + (happening.Fault == Fault.Kill ? settings.RestartSeconds : 0)) + after)).ToList();
        List<double> all = [], quiet = [], fault = [];
        var left = 0;
        foreach (var (account, changedAt, seconds) in latencies)
        {
            if (away.Any(spell => spell.Account == account && changedAt >= spell.From && changedAt < spell.To))
            {
                left++;
                continue;
            }

            all.Add(seconds);
            (faults.Any(spell => changedAt >= spell.From && changedAt < spell.To) ? fault : quiet).Add(seconds);
        }

        return (all, quiet, fault, left);
    }

    public async Task<string> WriteAsync(string directory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, Name + ".json"), JsonSerializer.Serialize(this, Indented), cancellationToken);
        var table = Markdown();
        await File.WriteAllTextAsync(Path.Combine(directory, Name + ".md"), table, cancellationToken);
        return table;
    }

    public string Markdown()
    {
        var day = Settings.DaySeconds;
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"## {Contestant}: {Settings.Days} days, {Settings.Accounts} accounts{(Faults.Count == 0 ? ", no faults" : "")}");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"{FinishedAt:yyyy-MM-dd HH:mm} UTC, {Machine}. A day lasted {day} s; changes were looked for every {Settings.PollSeconds} s, each window starting {Settings.OverlapSeconds} s before the last one ended.");
        text.AppendLine();
        text.AppendLine("| | |");
        text.AppendLine("| --- | --- |");
        Row("Orders in the API at the end", Verdict.Expected);
        Row("... of them from before their account was connected", HistoryOrders);
        Row("Changes made to them", Changes);
        Row(string.Create(CultureInfo.InvariantCulture, $"... of them shown late in the list, by up to {Settings.LateSeconds} s"), LateChanges);
        Row("**Held as the API has them**", Verdict.Matched);
        Row("**Missing**", Verdict.Missing);
        Row("**Held in an older version**", Verdict.Stale);
        Row("Held in a version the API never had", Verdict.Ahead);
        Row("**Held but not in the API**", Verdict.Extra);
        Row("**Held twice**", Verdict.Duplicates);
        text.AppendLine(CultureInfo.InvariantCulture, $"| How late a change arrived, median | {Late(LateP50Seconds)} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| ... 99th percentile | {Late(LateP99Seconds)} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| ... 99th percentile, away from faults | {Late(LateP99QuietSeconds)} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| ... 99th percentile, during a fault or the minute after | {Late(LateP99FaultSeconds)} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| ... worst | {Late(LateWorstSeconds)} |");
        Row("Changes followed for that, never seen", ProbesNeverSeen);
        Row("Changes followed but made while their account was disconnected, left out", ProbesWhileDisconnected);
        text.AppendLine(CultureInfo.InvariantCulture, $"| Longest an account went without a page while connected | {Late(LongestSilenceSeconds)}{(LongestSilenceAccount is null ? "" : $", {LongestSilenceAccount}")} |");
        Row("Requests to the API", Requests);
        Row("Refused for the limit (429)", Refused429);
        Row("Failed by the API (503)", Failed503);
        Row("Met the API down (502 or dropped)", Down);
        Row(string.Create(CultureInfo.InvariantCulture, $"Answered after {Settings.SlowSeconds} s"), Slow);
        Row("Pages served", PagesServed);
        Row("Records served", RecordsServed);
        Row($"Busiest second of one account (limit {Settings.Limit}, burst {Settings.Burst})", BusiestSecond);
        Row("Requests for one account while another ran", RequestsAtOnce);
        Row("Token exchanges", TokenExchanges);
        Row("Token exchanges met with the endpoint down (503)", TokenUnavailable);
        Row("Spent or unknown refresh tokens sent", TokensRefused);
        Row("Refresh tokens sent after their owner revoked them", RevokedTokensSent);
        Row("Contestant killed without warning", Kills);
        Row("Contestant replaced in a deploy", Deploys);
        Row("Contestant exited on its own", UnplannedExits);
        text.AppendLine(CultureInfo.InvariantCulture, $"| From a restart to the next page served, median | {Late(RecoverP50Seconds)} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| ... worst | {Late(RecoverWorstSeconds)} |");

        if (Faults.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("| Fault | Times |");
            text.AppendLine("| --- | --- |");
            foreach (var (fault, times) in Faults.OrderBy(pair => pair.Key))
                text.AppendLine(CultureInfo.InvariantCulture, $"| {fault} | {times} |");
        }

        if (Groups.Count > 1)
        {
            text.AppendLine();
            text.AppendLine("| Accounts | How many | Orders | Missing | Older version | Not in the API | Twice |");
            text.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
            foreach (var group in Groups)
                text.AppendLine(CultureInfo.InvariantCulture,
                    $"| {group.Group} | {group.Accounts} | {group.Verdict.Expected:N0} | {group.Verdict.Missing:N0} | {group.Verdict.Stale:N0} | {group.Verdict.Extra:N0} | {group.Verdict.Duplicates:N0} |");
        }

        return text.ToString();

        void Row(string what, long value) => text.AppendLine(CultureInfo.InvariantCulture, $"| {what} | {value:N0} |");

        string Late(double? seconds) => seconds is { } value
            ? string.Create(CultureInfo.InvariantCulture, $"{value:0.#} s ({value / day:0.##} days)")
            : "nothing measured";
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
}
