using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using SyncLane.Cli.Rehearsal;
using SyncLane.Http;

namespace SyncLane.Cli.Commands;

/// <summary>
/// <c>synclane rehearse recipe.jsonc</c>: runs the recipe through the real engine and a real PostgreSQL, against a
/// local twin of its API and through a year's worth of faults, and says whether a record was lost or left old. If one was,
/// it finds out why, and names a setting as the fix once it has tried it. No request goes to the real API, and no credential is asked for or read.
/// </summary>
internal static partial class RehearseCommand
{
    private const string NoVersion = "none";
    private const string DefaultSlice = "1d";

    /// <summary>Several worlds, because one can go well by luck; always the same, so two runs can be compared.</summary>
    private static readonly int[] Seeds = [1, 2, 3];

    public static Command Create(CliHost host)
    {
        var recipe = new Argument<string>("recipe") { Description = "The recipe file, such as one 'synclane init' wrote and 'synclane test' ran." };
        var every = new Option<string>("--every") { Description = "How often the job type runs: a length such as 15m, 1h or 1d.", DefaultValueFactory = _ => "15m" };
        var overlap = new Option<string?>("--overlap") { Description = "The job type's overlap. Left out, the one that is right for the recipe." };
        var slice = new Option<string?>("--slice") { Description = $"The job type's slice. Left out, {DefaultSlice}." };
        var key = new Option<string>("--keyed-by") { Description = "The path given to KeyedBy(...).", DefaultValueFactory = _ => RehearsalSettings.DefaultKey };
        var version = new Option<string>("--versioned-by")
        {
            Description = $"The path given to VersionedBy(...), or '{NoVersion}' for a table without one.",
            DefaultValueFactory = _ => RehearsalSettings.DefaultVersion
        };

        var command = new Command("rehearse", "Runs a recipe through a year's worth of faults against a local twin of its API, says whether a record was lost, why, and which setting keeps it.")
        {
            recipe, every, overlap, slice, key, version
        };
        command.SetAction((result, cancellationToken) => RunAsync(
            result.GetValue(recipe)!,
            new Asked(result.GetValue(every)!, result.GetValue(overlap), result.GetValue(slice), result.GetValue(key)!, result.GetValue(version)!),
            host, cancellationToken));
        return command;
    }

    internal static async Task<int> RunAsync(string file, Asked asked, CliHost host, CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(file, host.Directory);
        if (!File.Exists(path))
            return host.Fail(CliErrors.RecipeFileMissing(file));

        var parsed = HttpRecipe.Parse(await File.ReadAllTextAsync(path, cancellationToken));
        if (!parsed.Succeeded)
            return host.Fail(parsed.Errors);

        var recipe = parsed.Value!;
        if (Twin.CannotRehearse(recipe) is { } reason)
            return host.Fail(CliErrors.NotRehearsable(recipe.Name, reason));

        var read = Read(asked, recipe);
        if (!read.Succeeded)
            return host.Fail(read.Errors);

        if (host.Environment(RehearsalDatabase.Variable) is not { Length: > 0 } server)
            return host.Fail(CliErrors.RehearsalDatabaseMissing(RehearsalDatabase.Variable));

        if (!RehearsalDatabase.CanRead(server))
            return host.Fail(CliErrors.RehearsalDatabaseUnusable(RehearsalDatabase.Variable, sqlState: null));

        var settings = read.Value!;
        var report = new RehearsalReport(recipe, settings, host.Out);
        var seeds = Seeds[..(asked.Worlds ?? Seeds.Length)];
        report.Start(seeds.Length);
        var owner = new OneOwner(TestCommand.OwnerValue().Matches(JsonSerializer.Serialize(recipe)).Select(match => match.Groups["name"].Value).Where(name => name != "key").Distinct(StringComparer.Ordinal));
        try
        {
            return await RehearseAsync(new RehearsedRecipe(recipe, owner, server, host), recipe, settings, seeds, report, host, cancellationToken);
        }
        catch (SyncLaneException exception)
        {
            return host.Fail(exception.Errors);
        }
        catch (NpgsqlException exception)
        {
            // Only the kind: the server's message can hold a user or a host.
            return host.Fail(CliErrors.RehearsalDatabaseUnusable(RehearsalDatabase.Variable, (exception as PostgresException)?.SqlState));
        }
    }

    private static async Task<int> RehearseAsync(
        RehearsedRecipe rehearsed, HttpRecipe recipe, RehearsalSettings settings, int[] seeds, RehearsalReport report, CliHost host, CancellationToken cancellationToken)
    {
        var lived = await LiveAsync(rehearsed, settings, seeds, report, host, cancellationToken);
        if (!lived.Succeeded)
            return host.Fail(lived.Errors);

        var ends = lived.Value!;
        report.Verdict(ends);
        if (ends[^1].IsClean)
        {
            report.Settings("Use", settings);
            report.Circumstances(ends);
            return 0;
        }

        var seed = seeds[ends.Count - 1];
        report.Searching(seed);
        var findings = new List<Finding>();

        // Sequential: the clock waits until the whole process is idle, so two worlds would hold each other up.
        foreach (var suspect in Diagnosis.Suspects(ends[^1].Hazards))
        {
            var again = await rehearsed.LiveAsync(settings with { Windows = Math.Min(settings.Windows, Diagnosis.Windows) }, seed, suspect, cancellationToken);
            if (!again.Succeeded)
                return host.Fail(again.Errors);

            report.Alone(suspect, again.Value!);
            findings.Add(new Finding(suspect, again.Value!));
        }

        var causes = Diagnosis.Causes(findings);
        var remedy = Diagnosis.Remedy(recipe, settings, causes);
        IReadOnlyList<WorldEnd> tried = [];
        if (remedy is not null)
        {
            report.Trying(remedy);
            var better = await LiveAsync(rehearsed, remedy, seeds, report, host, cancellationToken);
            if (!better.Succeeded)
                return host.Fail(better.Errors);

            tried = better.Value!;
        }

        report.Why(causes);
        report.Fix(causes, remedy, tried);
        report.Circumstances(ends);
        return 1;
    }

    /// <summary>Lives the worlds until one loses a record: that is enough to fail, and the time goes to finding out why.</summary>
    private static async Task<SyncResult<IReadOnlyList<WorldEnd>>> LiveAsync(
        RehearsedRecipe rehearsed, RehearsalSettings settings, int[] seeds, RehearsalReport report, CliHost host, CancellationToken cancellationToken)
    {
        var ends = new List<WorldEnd>();

        // Sequential: the clock waits until the whole process is idle, so two worlds would hold each other up.
        foreach (var seed in seeds)
        {
            var started = host.Time.GetTimestamp();
            var lived = await rehearsed.LiveAsync(settings, seed, Trouble.All, cancellationToken);
            if (!lived.Succeeded)
                return SyncResult<IReadOnlyList<WorldEnd>>.Failure([.. lived.Errors]);

            ends.Add(lived.Value!);
            report.World(seed, lived.Value!, host.Time.GetElapsedTime(started));
            if (!lived.Value!.IsClean)
                break;
        }

        return SyncResult<IReadOnlyList<WorldEnd>>.Success(ends);
    }

    private static SyncResult<RehearsalSettings> Read(Asked asked, HttpRecipe recipe)
    {
        var errors = new List<SyncError>();
        TimeSpan Read(string option, string text, bool zero = false)
        {
            if (Parse(text) is { } length && (zero || length > TimeSpan.Zero))
                return length;

            errors.Add(CliErrors.LengthInvalid(option, text));
            return TimeSpan.Zero;
        }

        // An option that would change nothing is refused, so nobody takes it for a setting that was tried.
        var windowed = RecipeWindow.Of(recipe).Exists;
        foreach (var (option, value) in new[] { ("--overlap", asked.Overlap), ("--slice", asked.Slice) })
        {
            if (!windowed && value is not null)
                errors.Add(CliErrors.OptionNeedsWindow(option, recipe.Name));
        }

        var every = Read("--every", asked.Every);
        var slice = Read("--slice", asked.Slice ?? DefaultSlice);
        var overlap = asked.Overlap is { } given ? Read("--overlap", given, zero: true) : RehearsalSettings.OverlapFor(recipe, every);

        // Checked here, before the twin writes records by them; the table would check them only when the worker starts.
        foreach (var (option, path) in new[] { ("--keyed-by", asked.KeyedBy), ("--versioned-by", asked.VersionedBy) })
        {
            if (!RecordPath().IsMatch(path) && !(option == "--versioned-by" && path == NoVersion))
                errors.Add(CliErrors.PathInvalid(option, path));
        }

        return errors.Count > 0
            ? SyncResult<RehearsalSettings>.Failure([.. errors])
            : SyncResult<RehearsalSettings>.Success(new RehearsalSettings(every, overlap, slice, asked.KeyedBy, asked.VersionedBy == NoVersion ? null : asked.VersionedBy)
            {
                HasWindow = windowed,
                Windows = asked.Windows ?? (windowed ? RehearsalSettings.DefaultWindows : RehearsalSettings.DefaultRuns)
            });
    }

    /// <summary>A length such as <c>90s</c>, <c>15m</c>, <c>1h</c> or <c>7d</c>, or <c>null</c>.</summary>
    internal static TimeSpan? Parse(string text)
    {
        if (text.Length < 2 || !int.TryParse(text.AsSpan(0, text.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount > 100_000)
            return null;

        return text[^1] switch
        {
            's' => TimeSpan.FromSeconds(amount),
            'm' => TimeSpan.FromMinutes(amount),
            'h' => TimeSpan.FromHours(amount),
            'd' => TimeSpan.FromDays(amount),
            _ => null
        };
    }

    [GeneratedRegex(@"^\$(\.[A-Za-z0-9_\-]+)+\z")]
    private static partial Regex RecordPath();

    /// <summary>The options as they were typed, and what is not an option: how many windows a world lasts for, and how many worlds there are.</summary>
    internal sealed record Asked(
        string Every = "15m", string? Overlap = null, string? Slice = null, string KeyedBy = RehearsalSettings.DefaultKey, string VersionedBy = RehearsalSettings.DefaultVersion,
        int? Windows = null, int? Worlds = null);
}
