using System.Text.Json;
using System.Text.Json.Serialization;
using OneYear;
using OneYear.Generation;
using OneYear.World;
using OneYear.WithSyncLane;

// One image, several roles: the world (the API, the data it changes, and the judge), the contestant that syncs it
// with SyncLane, the sandbox where other contestants are written, and the audit of how an AI assistant wrote one.
// See README.md.
var settings = new Settings();

return args.FirstOrDefault() switch
{
    "world" => await WorldHost.RunAsync(settings),
    "synclane" => await Contestant.RunAsync(settings),
    "sandbox" => await Sandbox.RunAsync(settings),
    "gate" when args.Length >= 2 => Gate(args[1]),
    "audit" when args.Length >= 4 && Enum.TryParse<Side>(args[2], ignoreCase: true, out var side) =>
        await AuditAsync(args[1], side, args[3], args.ElementAtOrDefault(4) switch { "built" => true, "failed" => false, _ => null }),
    _ => Usage()
};

// Writes what the generation cost and made next to the contestant, and fails when it does not count.
static async Task<int> AuditAsync(string transcript, Side side, string folder, bool? builds)
{
    var generation = Audit.Read(File.Exists(transcript) ? File.ReadLines(transcript) : [], side, folder, builds);
    if (Directory.Exists(folder))
    {
        var json = JsonSerializer.Serialize(generation, new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } });
        await File.WriteAllTextAsync(Path.Combine(folder, "generation.json"), json + "\n");
    }

    Console.WriteLine(Audit.Describe(generation, Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))));
    return generation.Counts ? 0 : 1;
}

// Between the steps of a generation: whether a short world run says the program basically works, holding at least
// nine orders in ten. It decides whether the next step is worth paying for; it is not a score.
static int Gate(string directory)
{
    var report = Directory.Exists(directory)
        ? Directory.GetFiles(directory, "*.json").FirstOrDefault(path => !path.EndsWith("-calendar.json", StringComparison.Ordinal))
        : null;
    if (report is null)
    {
        Console.WriteLine("The world wrote no report.");
        return 1;
    }

    using var document = JsonDocument.Parse(File.ReadAllText(report));
    var verdict = document.RootElement.GetProperty("Verdict");
    var expected = verdict.GetProperty("Expected").GetInt64();
    var missing = verdict.GetProperty("Missing").GetInt64();
    Console.WriteLine($"The program held {expected - missing:N0} of {expected:N0} orders.");
    return expected > 0 && missing * 10 <= expected ? 0 : 1;
}

static int Usage()
{
    Console.Error.WriteLine("Usage: OneYear world|synclane|sandbox, OneYear audit <transcript> a|b <contestant folder> [built|failed], or OneYear gate <results folder>. Start the test with samples/OneYear/run.sh.");
    return 2;
}
