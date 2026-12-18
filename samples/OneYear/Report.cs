using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace OneYear;

/// <summary>One contestant's year, written as JSON for tools and as a Markdown table for people.</summary>
internal sealed record Report
{
    public required string Contestant { get; init; }
    public required DateTimeOffset FinishedAt { get; init; }
    public required Settings Settings { get; init; }
    public required string Machine { get; init; }
    public required Verdict Verdict { get; init; }
    public required long OrdersCreated { get; init; }
    public required long Changes { get; init; }
    public required int ProbesFollowed { get; init; }
    public required int ProbesNeverSeen { get; init; }
    public required double? LateP50Seconds { get; init; }
    public required double? LateP99Seconds { get; init; }
    public required double? LateWorstSeconds { get; init; }
    public required long Requests { get; init; }
    public required long Refused429 { get; init; }
    public required long Failed503 { get; init; }
    public required long PagesServed { get; init; }
    public required long RecordsServed { get; init; }
    public required int BusiestSecond { get; init; }
    public required long RequestsAtOnce { get; init; }
    public required long TokenExchanges { get; init; }
    public required long TokensRefused { get; init; }

    public static string Describe(string databaseVersion) =>
        $"{Environment.ProcessorCount} cores, {RuntimeInformation.OSDescription.Trim()}, {RuntimeInformation.FrameworkDescription}, PostgreSQL {databaseVersion}";

    public static double? Percentile(IReadOnlyList<double> values, double share)
    {
        if (values.Count == 0)
            return null;

        var sorted = values.Order().ToList();
        return sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(share * sorted.Count) - 1)];
    }

    public async Task<string> WriteAsync(string directory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var name = $"{FinishedAt.UtcDateTime:yyyy-MM-dd-HHmm}-{Contestant}";
        await File.WriteAllTextAsync(Path.Combine(directory, name + ".json"), JsonSerializer.Serialize(this, Indented), cancellationToken);
        var table = Markdown();
        await File.WriteAllTextAsync(Path.Combine(directory, name + ".md"), table, cancellationToken);
        return table;
    }

    public string Markdown()
    {
        var day = Settings.DaySeconds;
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"## {Contestant}: {Settings.Days} days, {Settings.Accounts} accounts");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"{FinishedAt:yyyy-MM-dd HH:mm} UTC, {Machine}. A day lasted {day} s; changes were looked for every {Settings.PollSeconds} s, each window starting {Settings.OverlapSeconds} s before the last one ended.");
        text.AppendLine();
        text.AppendLine("| | |");
        text.AppendLine("| --- | --- |");
        Row("Orders in the API at the end", Verdict.Expected);
        Row("Changes made to them", Changes);
        Row("**Held as the API has them**", Verdict.Matched);
        Row("**Missing**", Verdict.Missing);
        Row("**Held in an older version**", Verdict.Stale);
        Row("Held in a version the API never had", Verdict.Ahead);
        Row("**Held but not in the API**", Verdict.Extra);
        Row("**Held twice**", Verdict.Duplicates);
        text.AppendLine(CultureInfo.InvariantCulture, $"| How late a change arrived, median | {Late(LateP50Seconds)} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| ... 99th percentile | {Late(LateP99Seconds)} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| ... worst | {Late(LateWorstSeconds)} |");
        Row($"Changes followed for that, never seen", ProbesNeverSeen);
        Row("Requests to the API", Requests);
        Row("Refused for the limit (429)", Refused429);
        Row("Failed by the API (503)", Failed503);
        Row("Pages served", PagesServed);
        Row("Records served", RecordsServed);
        Row($"Busiest second of one account (limit {Settings.Limit}, burst {Settings.Burst})", BusiestSecond);
        Row("Requests for one account while another ran", RequestsAtOnce);
        Row("Token exchanges", TokenExchanges);
        Row("Spent or unknown refresh tokens sent", TokensRefused);
        return text.ToString();

        void Row(string what, long value) => text.AppendLine(CultureInfo.InvariantCulture, $"| {what} | {value:N0} |");

        string Late(double? seconds) => seconds is { } value
            ? string.Create(CultureInfo.InvariantCulture, $"{value:0.#} s ({value / day:0.##} days)")
            : "nothing measured";
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
}
