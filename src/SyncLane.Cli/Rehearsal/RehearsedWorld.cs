using Npgsql;
using SyncLane.Http;

namespace SyncLane.Cli.Rehearsal;

/// <summary>What one world left behind: the records the twin has, and how many of them the table lacks or holds as they were.</summary>
internal sealed record WorldEnd(int Records, int Changes, int Lost, int Old, int Extra, Hazards Hazards, IReadOnlyList<string> GivenUp)
{
    /// <summary>Records the API has that the table said were gone, at any time of the world.</summary>
    public int Hidden { get; init; }

    /// <summary>Records that a second look or a scan found missing or outdated and stored.</summary>
    public long Repaired { get; init; }

    public int Wrong => Lost + Old + Extra + Hidden;

    public bool IsClean => Wrong == 0;
}

/// <summary>
/// One life of a recipe: an application that runs it against the twin, on a clock that jumps, while a year's worth of
/// faults happens to it. The seed decides the world, so a world that went wrong can be lived again; the engine's own
/// threads are not decided, so its numbers move a little.
/// </summary>
/// <remarks>
/// A process is killed, frozen or cut off from the database while it holds a page, not at any moment: with a job every
/// quarter of an hour that takes a second, nearly every fault at random would meet a process that does nothing.
/// </remarks>
internal sealed class RehearsedWorld(HttpRecipe recipe, RehearsalSettings settings, OneOwner owner, NpgsqlConnectionStringBuilder database, int seed, Trouble trouble = Trouble.All)
{
    // As many as the one-year test bench of this repository deals in a year.
    private const int Kills = 24;
    private const int Deploys = 12;
    private const int Freezes = 6;
    public const int ApiOutages = 4;
    public const int LoweredLimits = 6;
    private const int DatabaseOutages = 4;

    private static readonly DateTimeOffset Start = new(2026, 1, 1, 6, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Restart = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SideBySide = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DatabaseOutage = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ApiOutage = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LoweredLimit = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a process stays frozen: until no later window reads what changed meanwhile again. Woken sooner, it would
    /// write old copies that the next window repairs, and nothing would show.
    /// </summary>
    private TimeSpan Freeze => settings.Overlap + 2 * settings.Every + TimeSpan.FromMinutes(5);

    /// <summary>After the last change: time for the last windows, and for a job that failed to try again.</summary>
    private static readonly TimeSpan Settling = TimeSpan.FromMinutes(10);

    /// <summary>
    /// When the API answers with empty lists: once for a few hours of one day, and once for so long that the look at the
    /// day before gets an empty list too. Both end early enough for looks to follow.
    /// </summary>
    private static readonly (TimeSpan After, TimeSpan Lasts) ShortBlindness = (TimeSpan.FromHours(4), TimeSpan.FromHours(3));
    private static readonly (TimeSpan After, TimeSpan Lasts) LongBlindness = (TimeSpan.FromHours(50), TimeSpan.FromHours(40));

    /// <summary>How long most of history looks empty: until it has loaded, and long before a scan reads it again.</summary>
    private static readonly TimeSpan HistoryBlindness = TimeSpan.FromHours(3);

    private enum Fault
    {
        Kill,
        Deploy,
        Freeze,
        DatabaseOutage
    }

    /// <summary>Lives the world and compares, or fails when the clock could not go on.</summary>
    public async Task<SyncResult<WorldEnd>> LiveAsync(CancellationToken cancellationToken)
    {
        using var clock = await RehearsalClock.CreateAsync(Start);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // On the thread pool from the first line, since that is where the clock looks for work.
        var life = Task.Run(() => LiveAsync(clock, stop.Token), stop.Token);
        if (await Task.WhenAny(life, clock.Broken) == life)
            return SyncResult<WorldEnd>.Success(await life);

        await stop.CancelAsync();
        return SyncResult<WorldEnd>.Failure(CliErrors.RehearsalStuck(await clock.Broken, RehearsalClock.Patience));
    }

    private async Task<WorldEnd> LiveAsync(RehearsalClock clock, CancellationToken cancellationToken)
    {
        var twin = new Twin(recipe, settings, clock, seed, trouble);
        var faults = Schedule(twin);
        var current = await StartAsync(twin, clock, cancellationToken);

        var hazards = new Hazards();
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        using var judged = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var repaired = new Dictionary<DateTimeOffset, long>();
        var judging = settings.MarkGone ? JudgeMarksAsync(twin, hidden, clock, judged.Token)
            : settings.Verify ? FollowLooksAsync(repaired, clock, judged.Token)
            : Task.CompletedTask;

        // Kept to the end with their doors shut, so no later process gets the port a dead one may still knock at.
        var killed = new List<RehearsedProcess>();
        try
        {
            clock.Start();

            var end = Start + settings.Period;
            var over = UntilAsync(clock, end, cancellationToken);

            // Sequential: faults happen one after another, as time passes.
            foreach (var (at, fault) in faults)
            {
                await UntilAsync(clock, Start + at, cancellationToken);
                var page = fault switch
                {
                    Fault.Deploy => Task.CompletedTask,
                    Fault.Freeze => current.Clock.FreezeAtNextPage(Freeze),
                    _ => current.Clock.NextPage()
                };

                // With a long period some faults find no page before the end. They are not counted.
                await Task.WhenAny(page, over);
                if (!page.IsCompleted || clock.GetUtcNow() >= end)
                    break;

                switch (fault)
                {
                    case Fault.Kill:
                        current.Kill();
                        killed.Add(current);
                        await Task.Delay(Restart, clock, cancellationToken);
                        current = await StartAsync(twin, clock, cancellationToken);
                        hazards = hazards with { Kills = hazards.Kills + 1 };
                        break;

                    case Fault.DatabaseOutage:
                        current.Door.Shut();
                        await Task.Delay(DatabaseOutage, clock, cancellationToken);
                        current.Door.Open();
                        hazards = hazards with { DatabaseOutages = hazards.DatabaseOutages + 1 };
                        break;

                    default:
                        var old = current;
                        current = await StartAsync(twin, clock, cancellationToken);
                        await Task.Delay(SideBySide + (fault == Fault.Freeze ? Freeze : TimeSpan.Zero), clock, cancellationToken);
                        await old.StopAsync();
                        await old.DisposeAsync();
                        hazards = fault == Fault.Freeze ? hazards with { StalePages = hazards.StalePages + 1 } : hazards with { Deploys = hazards.Deploys + 1 };
                        break;
                }
            }

            await over;
            await Task.Delay(Settling + 3 * settings.Every, clock, cancellationToken);

            var givenUp = await current.GivenUpAsync(cancellationToken);
            await judged.CancelAsync();
            await judging;
            var compared = await CompareAsync(twin, hazards, givenUp, cancellationToken) with { Hidden = hidden.Count, Repaired = repaired.Values.Sum() };
            await current.StopAsync();
            return compared;
        }
        finally
        {
            await Task.WhenAll(killed.Append(current).Select(process => process.DisposeAsync().AsTask()));
        }
    }

    /// <summary>
    /// Starts a process while time stands still: just after a kill nothing else waits for the near future, and the moment
    /// in which its first connection reaches the door would let the clock jump to the end.
    /// </summary>
    private async Task<RehearsedProcess> StartAsync(Twin twin, RehearsalClock clock, CancellationToken cancellationToken)
    {
        clock.Hold();
        try
        {
            return await RehearsedProcess.StartAsync(recipe, settings, owner, database, twin, clock, cancellationToken);
        }
        finally
        {
            clock.Release();
        }
    }

    /// <summary>When each fault happens; the ones that are the API's own are given to the twin.</summary>
    private List<(TimeSpan At, Fault Fault)> Schedule(Twin twin)
    {
        var random = new Random(seed + 7);

        // Not in the first and last tenth: there the first process is still starting, or nothing would follow the fault.
        TimeSpan Some() => settings.Period * (0.1 + 0.8 * random.NextDouble());

        var faults = new List<(TimeSpan At, Fault Fault)>();
        foreach (var (fault, count) in new[] { (Fault.Kill, Kills), (Fault.Deploy, Deploys), (Fault.Freeze, Freezes), (Fault.DatabaseOutage, DatabaseOutages) })
            faults.AddRange(Enumerable.Range(0, count).Select(_ => (Some(), fault)));

        IEnumerable<(DateTimeOffset From, DateTimeOffset To)> Spells(int count, TimeSpan lasting) =>
            Enumerable.Range(0, count).Select(_ => Start + Some()).Select(from => (from, from + lasting));

        twin.Outages.AddRange(Spells(ApiOutages, ApiOutage));
        twin.Lowered.AddRange(Spells(LoweredLimits, LoweredLimit));
        if (settings.HasWindow && trouble.HasFlag(Trouble.ShortLists))
            twin.Blind.AddRange([(Start + ShortBlindness.After, Start + ShortBlindness.After + ShortBlindness.Lasts), (Start + LongBlindness.After, Start + LongBlindness.After + LongBlindness.Lasts)]);

        if (settings.HasWindow && trouble.HasFlag(Trouble.ShortHistory))
            twin.BlindToHistory = (Start + HistoryBlindness, Start - 2 * settings.Slice);

        // Left out only now, so that the ones that stay happen when they did in the world with all of them.
        if (!trouble.HasFlag(Trouble.Interruptions))
        {
            twin.Outages.Clear();
            twin.Lowered.Clear();
        }

        return [.. faults.Where(fault => trouble.HasFlag(fault.Fault == Fault.Freeze ? Trouble.StalePages : Trouble.Interruptions)).OrderBy(fault => fault.At)];
    }

    private async Task<WorldEnd> CompareAsync(Twin twin, Hazards hazards, IReadOnlyList<string> givenUp, CancellationToken cancellationToken)
    {
        var held = new Dictionary<string, int>(StringComparer.Ordinal);
        await using (var source = NpgsqlDataSource.Create(database.ConnectionString))
        await using (var command = source.CreateCommand($"SELECT key, (record ->> '{Twin.VersionField}')::int FROM synclane.{RehearsedProcess.Table}{(settings.MarkGone ? " WHERE gone_at IS NULL" : "")}"))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            // Sequential: rows of one data reader.
            while (await reader.ReadAsync(cancellationToken))
                held.Add(reader.GetString(0), reader.GetInt32(1));
        }

        var (truth, changes, struck) = twin.End();
        var lost = truth.Count(record => !held.ContainsKey(record.Id));
        var old = truth.Count(record => held.TryGetValue(record.Id, out var version) && version < record.Version);
        return new WorldEnd(truth.Count, changes, lost, old, held.Count - (truth.Count - lost), hazards + struck, givenUp);
    }

    /// <summary>
    /// Looks at the marks all through the world: one that was wrong is taken back when the record is read again, so at the
    /// end nothing would show of it.
    /// </summary>
    private async Task JudgeMarksAsync(Twin twin, HashSet<string> hidden, RehearsalClock clock, CancellationToken cancellationToken)
    {
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        try
        {
            // Sequential: a polling loop.
            while (true)
            {
                await Task.Delay(settings.Every / 2, clock, cancellationToken);
                await using var command = source.CreateCommand($"SELECT coalesce(array_agg(key), '{{}}') FROM synclane.{RehearsedProcess.Table} WHERE gone_at IS NOT NULL");
                hidden.UnionWith(((string[])(await command.ExecuteScalarAsync(cancellationToken))!).Except(twin.Deleted()));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The world is over.
        }
    }

    /// <summary>Notes what each day's look and each scan found, which the next one's replaces.</summary>
    private async Task FollowLooksAsync(Dictionary<DateTimeOffset, long> repaired, RehearsalClock clock, CancellationToken cancellationToken)
    {
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        try
        {
            // Sequential: a polling loop.
            while (true)
            {
                await Task.Delay(settings.Every, clock, cancellationToken);
                await using var command = source.CreateCommand(
                    """
                    SELECT day, missing + outdated FROM synclane.looks WHERE missing + outdated > 0
                    UNION ALL
                    SELECT scan_at, scan_missing + scan_outdated FROM synclane.looks WHERE scan_missing + scan_outdated > 0
                    """);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);

                // Sequential: rows of one data reader.
                while (await reader.ReadAsync(cancellationToken))
                    repaired[reader.GetFieldValue<DateTimeOffset>(0)] = reader.GetInt64(1);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The world is over.
        }
    }

    private static Task UntilAsync(RehearsalClock clock, DateTimeOffset at, CancellationToken cancellationToken) =>
        at - clock.GetUtcNow() is var left && left > TimeSpan.Zero ? Task.Delay(left, clock, cancellationToken) : Task.CompletedTask;
}
