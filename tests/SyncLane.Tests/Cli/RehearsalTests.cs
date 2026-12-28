using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using Npgsql;
using SyncLane.Cli;
using SyncLane.Cli.Commands;
using SyncLane.Cli.Mcp;
using SyncLane.Cli.Rehearsal;
using SyncLane.Http;
using SyncLane.Tests.Support;

namespace SyncLane.Tests.Cli;

/// <summary>
/// <c>synclane rehearse</c>: the clock that jumps, the twin of an API, the door to the database, and whole worlds on a
/// real PostgreSQL. They run alone, because the clock waits until nothing in this process works.
/// </summary>
[Collection(WallClockCollection.Name)]
public sealed class RehearsalTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 6, 0, 0, TimeSpan.Zero);

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("synclane-rehearsal-");
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();

    public void Dispose()
    {
        _folder.Delete(recursive: true);
        _out.Dispose();
        _error.Dispose();
    }

    [Fact(Timeout = 60_000)]
    public async Task The_clock_jumps_over_a_month_of_waiting_and_not_over_work()
    {
        using var clock = await RehearsalClock.CreateAsync(Start);
        clock.Start();

        await Task.Run(() => Task.Delay(TimeSpan.FromDays(30), clock));
        Assert.Equal(Start.AddDays(30), clock.GetUtcNow());

        clock.Hold();
        var waiting = Task.Run(() => Task.Delay(TimeSpan.FromSeconds(1), clock));
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.False(waiting.IsCompleted);
        Assert.Equal(Start.AddDays(30), clock.GetUtcNow());

        clock.Release();
        await waiting;
    }

    [Fact(Timeout = 60_000)]
    public async Task A_dead_process_hears_no_timer_and_a_frozen_one_hears_it_when_it_wakes()
    {
        using var clock = await RehearsalClock.CreateAsync(Start);
        var dead = new ProcessClock(clock);
        var frozen = new ProcessClock(clock);
        var heard = new List<(string Who, TimeSpan At)>();
        void Hear(string who)
        {
            lock (heard)
                heard.Add((who, clock.GetUtcNow() - Start));
        }

        using var first = dead.CreateTimer(_ => Hear("dead"), null, TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);
        using var second = frozen.CreateTimer(_ => Hear("frozen"), null, TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);
        dead.Kill();
        var froze = frozen.FreezeAtNextPage(TimeSpan.FromSeconds(90));
        Assert.False(froze.IsCompleted);
        Assert.Equal(TimeSpan.FromSeconds(90), frozen.PageArrived());
        Assert.Null(frozen.PageArrived());
        Assert.True(froze.IsCompleted);

        clock.Start();
        await Task.Run(() => Task.Delay(TimeSpan.FromMinutes(5), clock));

        var (who, at) = Assert.Single(heard);
        Assert.Equal("frozen", who);
        Assert.InRange(at, TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(91));
    }

    [Fact(Timeout = 60_000)]
    public async Task The_clock_waits_while_the_database_owes_an_answer_and_no_longer()
    {
        using var clock = await RehearsalClock.CreateAsync(Start);
        using var database = new TcpListener(IPAddress.Loopback, 0);
        database.Start();
        await using var door = new DatabaseDoor("127.0.0.1", ((IPEndPoint)database.LocalEndpoint).Port, clock);
        clock.Start();
        using var process = new TcpClient();
        await process.ConnectAsync(IPAddress.Loopback, door.Port);
        using var server = await database.AcceptTcpClientAsync();
        byte[] opening = [0, 0, 0, 8, 0, 3, 0, 0];
        byte[] ready = [(byte)'Z', 0, 0, 0, 5, (byte)'I'];
        byte[] query = [(byte)'Q', 0, 0, 0, 6, (byte)';', 0];

        await process.GetStream().WriteAsync(opening);
        await StandsUntil(() => server.GetStream().WriteAsync(ready).AsTask());

        // Two questions in one go want two answers, however the bytes are cut up.
        byte[] twoQueries = [.. query, .. query];
        byte[] oneAnswerAndAHalf = [.. ready, .. ready[..3]];
        await process.GetStream().WriteAsync(twoQueries);
        await server.GetStream().ReadExactlyAsync(new byte[opening.Length + 2 * query.Length]);
        await server.GetStream().WriteAsync(oneAnswerAndAHalf);
        await StandsUntil(() => server.GetStream().WriteAsync(ready.AsMemory(3)).AsTask());

        // Cut in the middle of a question, time stands until the process has noticed: a cut it missed would look like days of silence.
        await process.GetStream().WriteAsync(query);
        door.Shut();
        await StandsUntil(() =>
        {
            process.Dispose();
            return Task.CompletedTask;
        });

        async Task StandsUntil(Func<Task> release)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            var waiting = Task.Run(() => Task.Delay(TimeSpan.FromHours(1), clock));
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            Assert.False(waiting.IsCompleted);
            await release();
            await waiting;
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task A_door_still_opens_after_callers_that_hung_up_and_an_outage()
    {
        using var clock = await RehearsalClock.CreateAsync(Start);
        using var database = new TcpListener(IPAddress.Loopback, 0);
        database.Start();
        await using var door = new DatabaseDoor("127.0.0.1", ((IPEndPoint)database.LocalEndpoint).Port, clock);
        door.Shut();

        // Sequential: callers come one after another, each gone at once, as a process whose connection was refused tries again.
        for (var caller = 0; caller < 300; caller++)
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { LingerState = new LingerOption(true, 0) };
            await socket.ConnectAsync(IPAddress.Loopback, door.Port);
        }

        door.Open();
        using var process = new TcpClient();
        await process.ConnectAsync(IPAddress.Loopback, door.Port);
        using var served = await database.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(served.Connected);
    }

    /// <summary>
    /// Hard, and fair: a list read by page number loses what moved under the reader, one read by cursor does not, and
    /// whoever reads the same time again in a later window has everything.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("page", true)]
    [InlineData("offset", true)]
    [InlineData("cursor", false)]
    [InlineData("last record", false)]
    [InlineData("next URL", false)]
    [InlineData("Link header", false)]
    [InlineData("page in the body", true)]
    [InlineData("cursor in the body", false)]
    [InlineData("last record in the body", false)]
    public async Task The_twin_moves_pages_under_its_reader_and_a_later_window_makes_up_for_it(string paging, bool skips)
    {
        var recipe = Recipe(paging);
        using var clock = await RehearsalClock.CreateAsync(Start);

        // A period of a day: nothing but the hazards changes in the seconds this takes.
        var twin = new Twin(recipe, Settings() with { Every = TimeSpan.FromDays(1) }, clock, seed: 1);
        clock.Start();

        var first = (await Task.Run(() => ReadAllAsync(twin, recipe, Start))).Select(record => record.Id).ToList();
        var second = (await Task.Run(() => ReadAllAsync(twin, recipe, Start.AddHours(1)))).Select(record => record.Id);

        var truth = twin.End().Records.Select(record => record.Id).ToHashSet();
        Assert.Equal(first.Count, first.Distinct().Count());

        var missed = truth.Except(first).Count();
        Assert.True(skips ? missed > 50 : missed == 0, $"{missed} of {truth.Count} missed");
        Assert.True(truth.SetEquals(first.Union(second)), $"{truth.Except(first.Union(second)).Count()} never listed");
    }

    /// <summary>
    /// A machine that is busy, or an answer that takes its time, leaves minutes between two pages, and the list goes on
    /// changing. What a first window missed must still be in the second one, or right settings would be called wrong.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("page")]
    [InlineData("offset")]
    public async Task A_slow_reader_still_finds_in_a_later_window_what_the_first_one_missed(string paging)
    {
        var recipe = Recipe(paging);
        using var clock = await RehearsalClock.CreateAsync(Start);
        var twin = new Twin(recipe, Settings() with { Every = TimeSpan.FromHours(1) }, clock, seed: 1);
        clock.Start();

        var first = await Task.Run(() => ReadAllAsync(twin, recipe, Start));
        var second = await Task.Run(() => ReadAllAsync(twin, recipe, Start.AddHours(1), () => Task.Delay(TimeSpan.FromMinutes(5), clock)));

        // What changed after the first window ended is in the second one for the first time, so a third one makes up for it.
        var due = twin.End().Records.Where(record => record.ChangedAt < Start).Select(record => (record.Id, record.Version)).ToList();
        var missed = due.Except(first.Union(second)).ToList();
        Assert.True(missed.Count == 0, $"{missed.Count} of {due.Count} missed, such as {missed.FirstOrDefault()}");
    }

    [Fact(Timeout = 60_000)]
    public async Task A_recipe_the_twin_cannot_stand_in_for_is_refused_with_the_reason()
    {
        var exit = await Rehearse(Json(Paging("page")).Replace("\"lateBy\": 0", "\"format\": \"date\""), new RehearseCommand.Asked(), server: "Host=unused");

        Assert.Equal(1, exit);
        Assert.Contains("SL6022", _error.ToString());
        Assert.Contains("dates without a time", _error.ToString());
    }

    [Theory(Timeout = 60_000)]
    [InlineData("--overlap")]
    [InlineData("--slice")]
    public async Task An_option_for_a_window_is_refused_when_the_recipe_has_none(string option)
    {
        var asked = option == "--slice" ? new RehearseCommand.Asked(Slice: "1d") : new RehearseCommand.Asked(Overlap: "10m");

        Assert.Equal(1, await Rehearse(Without(Json(Paging("page")), "since", "until"), asked, server: "Host=unused"));
        Assert.Contains("SL6025", _error.ToString());
        Assert.Contains(option, _error.ToString());
    }

    /// <summary>A recipe can write its window anywhere, and a host can come from the owner. The twin answers for all of them.</summary>
    [Theory]
    [InlineData("""{ "url": "https://api.example.com/items/{{window.start}}/{{ window.end }}" }""", true, true)]
    [InlineData("""{ "method": "POST", "url": "https://api.example.com/items", "body": { "filter": "changed ge {{window.start}}" } }""", true, false)]
    [InlineData("""{ "url": "https://{{owner.region}}/items", "hosts": ["*.example.com"] }""", false, false)]
    public void The_twin_is_told_the_window_wherever_the_recipe_writes_it(string request, bool start, bool end)
    {
        var parsed = HttpRecipe.Parse($$"""{ "name": "example-shop/items", "request": {{request}} }""");
        Assert.True(parsed.Succeeded, string.Join(" ", parsed.Errors));

        var rehearsed = Twin.Rehearsed(parsed.Value!);

        Assert.True(rehearsed.Validate().Succeeded, string.Join(" ", rehearsed.Validate().Errors));
        Assert.Equal(new RecipeWindow(start, end), RecipeWindow.Of(parsed.Value!));
        Assert.Equal((start ? 1 : 0) + (end ? 1 : 0), rehearsed.Request.Headers.Count);
        Assert.StartsWith("https://api.example.com/items", rehearsed.Request.Url);
        Assert.Null(rehearsed.Request.Hosts);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("15", "$.id", "--every")]
    [InlineData("0m", "$.id", "--every")]
    [InlineData("15m", "id", "--keyed-by")]
    public async Task An_option_that_cannot_be_read_is_named(string every, string key, string option)
    {
        var exit = await Rehearse(Json(Paging("page")), new RehearseCommand.Asked(Every: every, KeyedBy: key), server: "Host=unused");

        Assert.Equal(1, exit);
        Assert.Contains("SL6023", _error.ToString());
        Assert.Contains($"{option} is", _error.ToString());
    }

    [Fact(Timeout = 60_000)]
    public async Task Without_a_server_the_command_says_which_variable_to_set()
    {
        Assert.Equal(1, await Rehearse(Json(Paging("page")), new RehearseCommand.Asked(), server: null));
        Assert.Contains("SL6020", _error.ToString());
        Assert.Contains("SYNCLANE_REHEARSAL_DB", _error.ToString());
    }

    [Theory(Timeout = 60_000)]
    [InlineData("Host=127.0.0.1;Port=1;Username=nobody;Password={0};Database=nothing")]
    [InlineData("Host=127.0.0.1;Unknown={0}")]
    public async Task A_server_that_cannot_be_used_is_reported_without_its_connection_string(string server)
    {
        var secret = Guid.NewGuid().ToString("N");

        Assert.Equal(1, await Rehearse(Json(Paging("page")), new RehearseCommand.Asked(), string.Format(server, secret)));
        Assert.Contains("SL6021", _error.ToString());
        Assert.DoesNotContain(secret, _out.ToString() + _error);
        Assert.DoesNotContain("127.0.0.1", _out.ToString() + _error);
    }

    [Theory]
    [InlineData("page", 0, 15)]
    [InlineData("page", 3600, 60)]
    [InlineData("cursor", 0, 10)]
    [InlineData("cursor", 1200, 20)]
    public void An_overlap_left_out_is_the_one_that_is_right_for_the_recipe(string paging, int lateBy, int minutes)
    {
        var recipe = HttpRecipe.Parse(Json(Paging(paging), lateBy)).Value!;

        Assert.Equal(TimeSpan.FromMinutes(minutes), RehearsalSettings.OverlapFor(recipe, TimeSpan.FromMinutes(15)));
    }

    /// <summary>
    /// A change comes late only for a window that is read within the minute after its end, so how many do is the engine's
    /// timing: 138 to 152 in 14 worlds, and 46 to 112 in 10 whose clock was made to jump before work had passed from one
    /// thread to the next, as on a busy machine. None of them lost a record. The least that is asked for stays below that.
    /// </summary>
    [PostgresFact]
    public async Task Right_settings_lose_nothing_whatever_happens_and_leave_nothing_on_the_server()
    {
        var before = await DatabasesAsync();

        var end = await LiveAsync("page", Settings());

        Assert.True(end.IsClean, $"{end}");
        Assert.Empty(end.GivenUp);
        Assert.True(end.Hazards is { MovedPages: > 100, LateChanges: > 20, StalePages: 6, Kills: 24, DatabaseOutages: 4, Deploys: 12 }, $"{end}");
        Assert.Equal(before, await DatabasesAsync());
    }

    /// <summary>
    /// A list read whole has a page moved once a run at most, which came to between 40 and 76 in 47 worlds, and one read by
    /// time to more than 360. The least that is asked for stays well below that: the engine's timing decides the rest.
    /// </summary>
    [PostgresTheory]
    [InlineData("Link header", true, 100)]
    [InlineData("last record", true, 100)]
    [InlineData("change time", true, 100)]
    [InlineData("cursor in the body", true, 100)]
    [InlineData("page", false, 20)]
    public async Task Right_settings_lose_nothing_with_a_window_that_has_no_end_or_none_at_all(string paging, bool hasStart, int movedPages)
    {
        var json = hasStart ? Without(Json(Paging(paging), lateBy: 60), "until") : Without(Json(Paging(paging)), "since", "until");
        var settings = hasStart ? Settings() : Settings() with { Overlap = TimeSpan.Zero, HasWindow = false };

        var end = await LiveJsonAsync(json, settings);

        Assert.True(end.IsClean, $"{end}");
        Assert.True(end.Hazards.MovedPages > movedPages, $"{end}");
        Assert.True(end.Hazards is { StalePages: 6, Kills: 24, DatabaseOutages: 4, Deploys: 12 }, $"{end}");
    }

    [PostgresFact]
    public async Task A_table_that_does_not_mark_what_is_gone_keeps_the_deleted_records_it_has_read()
    {
        var end = await LiveJsonAsync(Without(Json(Paging("cursor")), "since", "until"), Whole(), Trouble.All | Vanishing);

        // A record made and deleted between two readings was on no page, so the table never had it. Whether the world has
        // one depends on the engine's timing.
        Assert.True(end.Extra > 10 && end.Extra <= end.Hazards.Deletions, $"{end}");
        Assert.True(end is { Lost: 0, Old: 0 }, $"{end}");
    }

    /// <summary>Lists come short, whole for a while empty, and lose records that come back: none of that may mark a record the API has.</summary>
    [PostgresTheory]
    [InlineData("cursor", 1)]
    [InlineData("last record", 2)]
    [InlineData("next URL", 3)]
    public async Task A_table_that_marks_what_is_gone_marks_every_deleted_record_and_no_other(string paging, int seed)
    {
        var end = await LiveJsonAsync(Without(Json(Paging(paging)), "since", "until"), Whole() with { MarkGone = true }, Trouble.All | Vanishing, seed);

        Assert.True(end.IsClean, $"{end}");
        Assert.True(end.Hazards is { Deletions: > 10, ShortLists: > 8, Absences: > 5, Kills: 24, StalePages: 6 }, $"{end}");
    }

    /// <summary>Two at once, as an assistant may ask: they wait for each other, since they would hold each other's clock.</summary>
    [PostgresFact]
    public async Task An_assistant_gets_the_report_of_one_world_and_sees_each_line_as_it_is_written()
    {
        await File.WriteAllTextAsync(Path.Join(_folder.FullName, "items.jsonc"), Without(Json(Paging("page")), "since", "until"));
        var tools = new RecipeTools(Host(PostgresTest.ListenConnectionString));
        var progress = new Lines();

        var texts = await Task.WhenAll(
            tools.RehearseAsync("items.jsonc", progress: progress),
            tools.RehearseAsync("items.jsonc", versionedBy: "none"));

        Assert.All(texts, text => Assert.StartsWith("Done.", text));
        Assert.All(texts, text => Assert.Contains("in 1 world.", text));
        Assert.All(texts, text => Assert.Contains("PASSED", text));
        Assert.All(texts, text => Assert.Contains("it lives three", text));
        Assert.All(progress.Written, line => Assert.Contains(line, texts[0]));
        Assert.Contains(progress.Written, line => line.StartsWith("World 1", StringComparison.Ordinal));
    }

    /// <summary>History is read once. By page number and without an end it is read forwards, and no setting makes up for what moves.</summary>
    [PostgresFact]
    public async Task A_loss_that_only_the_recipe_can_mend_is_not_blamed_on_a_setting_or_on_SyncLane()
    {
        var exit = await Rehearse(Without(Json(Paging("page"), lateBy: 60), "until"), new RehearseCommand.Asked(Windows: 96), PostgresTest.ListenConnectionString);

        var said = _out.ToString();
        Assert.Equal(1, exit);
        Assert.True(said.Contains("Send {{window.end}} too", StringComparison.Ordinal), $"{said}{_error}");
        Assert.DoesNotContain("Please report it", said);
    }

    /// <summary>One lost record is luck, and the next rehearsal may not have it. So each wrong setting must lose many, every time.</summary>
    [PostgresTheory]
    [InlineData("an overlap shorter than every, with numbered pages")]
    [InlineData("an overlap shorter than the delay of changes")]
    [InlineData("the same, with a next URL and no end")]
    [InlineData("no version")]
    public async Task A_wrong_setting_is_found_by_more_than_luck(string wrong)
    {
        var end = await (wrong switch
        {
            "no version" => LiveAsync("page", Settings() with { VersionedBy = null }),
            "an overlap shorter than every, with numbered pages" => LiveAsync("page", Settings() with { Overlap = TimeSpan.FromMinutes(10) }),
            "the same, with a next URL and no end" => LiveJsonAsync(Without(Json(Paging("next URL"), lateBy: 60), "until"), Settings() with { Overlap = TimeSpan.Zero }),
            _ => LiveAsync("cursor", Settings() with { Overlap = TimeSpan.Zero })
        });

        Assert.True(end.Lost + end.Old >= 20, $"{end}");
        Assert.Equal(0, end.Extra);
    }

    /// <summary>Two wrong settings lose records in three ways. Each is named, what is innocent is not, and the fix was tried.</summary>
    [PostgresFact]
    public async Task A_recipe_that_loses_records_is_told_every_reason_and_a_fix_that_was_tried()
    {
        var asked = new RehearseCommand.Asked(Overlap: "0m", VersionedBy: "none", Windows: 96);

        var exit = await Rehearse(Json(Paging("page"), lateBy: 60), asked, PostgresTest.ListenConnectionString);

        // The whole report in the message: these worlds differ from one machine to the next, and the report says how.
        var said = _out.ToString();
        void Says(string text) => Assert.True(said.Contains(text, StringComparison.Ordinal), $"Not said: {text}{Environment.NewLine}{said}{_error}");

        Assert.Equal(1, exit);
        Says("FAILED");
        Says("The API pages by number");
        Says("A change can show up in the list 60 s after");
        Says("A process froze with a page in hand");
        Assert.DoesNotContain("A process or the API was interrupted", said);
        Says("Fix      overlap 15m instead of 0s and a version for each record. Tried in 3 worlds");
        Says("every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(15))");
        Says("table => table.VersionedBy(\"$.updated_at\")");
    }

    /// <summary>
    /// The API answers with empty lists for three hours, and later for forty: long enough that the look at a finished day
    /// gets an empty list too, and must not take it for a confirmation. What it repaired was missing until then, so no
    /// second world has to show what is lost without it: a week takes half a minute, and more on a slow machine.
    /// </summary>
    [PostgresFact(Timeout = 600_000)]
    public async Task A_second_look_finds_every_record_an_empty_list_hid()
    {
        var end = await LiveJsonAsync(Json(Paging("page"), lateBy: 60), Settings() with { Verify = true }, Trouble.All | Trouble.ShortLists);

        Assert.True(end.IsClean, $"{end}");
        Assert.Empty(end.GivenUp);
        Assert.True(end.Repaired > 500, $"{end}");
        Assert.True(end.Hazards.ShortLists > 100, $"{end}");
    }

    [PostgresFact(Timeout = 600_000)]
    public async Task A_second_look_at_days_that_were_read_right_finds_nothing()
    {
        var end = await LiveJsonAsync(Json(Paging("page"), lateBy: 60), Settings() with { Verify = true });

        Assert.True(end.IsClean, $"{end}");
        Assert.Equal(0, end.Repaired);
    }

    /// <summary>
    /// Three of the five days of history are empty while it loads. No daily look reaches back that far, so what the table
    /// lacks stays missing until the history is read again.
    /// </summary>
    [PostgresFact(Timeout = 600_000)]
    public async Task A_scan_of_the_history_finds_what_was_missing_when_it_loaded()
    {
        var end = await LiveJsonAsync(Json(Paging("cursor"), lateBy: 60), Settings() with { Verify = true }, Trouble.All | Trouble.ShortHistory);

        Assert.True(end.IsClean, $"{end}");
        Assert.Empty(end.GivenUp);
        Assert.True(end.Repaired > 1_000, $"{end}");
    }

    [Theory]
    [InlineData("page", 0, true, (int)Trouble.MovedPages, 15, true)]
    [InlineData("cursor", 1200, true, (int)Trouble.LateChanges, 20, true)]
    [InlineData("page", 0, false, (int)Trouble.StalePages, 0, true)]
    [InlineData("page", 0, false, (int)Trouble.MovedPages, 15, false)]
    [InlineData("page", 0, false, (int)Trouble.None, 15, true)]
    public void A_remedy_changes_only_what_the_cause_asks_for(string paging, int lateBy, bool versioned, int cause, int minutes, bool versionedAfter)
    {
        var recipe = HttpRecipe.Parse(Json(Paging(paging), lateBy)).Value!;
        var settings = Settings() with { Overlap = TimeSpan.Zero, VersionedBy = versioned ? RehearsalSettings.DefaultVersion : null };

        var remedy = Diagnosis.Remedy(recipe, settings, (Trouble)cause)!;

        Assert.Equal(TimeSpan.FromMinutes(minutes), remedy.Overlap);
        Assert.Equal(versionedAfter, remedy.VersionedBy is not null);
    }

    [Theory]
    [InlineData(196, 1, (int)Trouble.MovedPages)]
    [InlineData(196, 54, (int)(Trouble.MovedPages | Trouble.Interruptions))]
    [InlineData(0, 1, (int)Trouble.Interruptions)]
    [InlineData(0, 0, (int)Trouble.None)]
    public void The_odd_record_beside_a_real_cause_is_not_a_second_cause(int byPages, int byInterruptions, int causes)
    {
        static Finding Lost(Trouble trouble, int records) => new(trouble, new WorldEnd(1000, 0, records, 0, 0, new Hazards(), []));

        Assert.Equal((Trouble)causes, Diagnosis.Causes([Lost(Trouble.MovedPages, byPages), Lost(Trouble.Interruptions, byInterruptions)]));
    }

    [Fact]
    public void Settings_that_are_already_the_recommended_ones_have_no_remedy() =>
        Assert.Null(Diagnosis.Remedy(Recipe("page"), Settings(), Trouble.MovedPages));

    /// <summary>
    /// On a slow machine the one job that loses records can fail once, read its slice again and find them. The world with
    /// moved pages alone was clean then, and the report blamed SyncLane for what the recipe does.
    /// </summary>
    [Theory]
    [InlineData(false, "Send {{window.end}} too", "Please report it")]
    [InlineData(true, "Please report it", "Send {{window.end}} too")]
    public void A_loss_no_trouble_repeats_alone_is_blamed_on_the_recipe_when_it_reads_history_forward(bool sendsEnd, string says, string saysNot)
    {
        var json = Json(Paging("page"));
        var report = new RehearsalReport(HttpRecipe.Parse(sendsEnd ? json : Without(json, "until")).Value!, Settings(), _out);

        report.Why(Trouble.None);
        report.Fix(Trouble.None, remedy: null, []);

        Assert.Contains(says, _out.ToString());
        Assert.DoesNotContain(saysNot, _out.ToString());
        Assert.Equal(sendsEnd, _out.ToString().Contains("Not found", StringComparison.Ordinal));
    }

    [Fact]
    public void A_setting_that_was_tried_and_still_lost_records_is_not_called_a_fix()
    {
        var asked = Settings() with { Overlap = TimeSpan.Zero };
        var report = new RehearsalReport(Recipe("page"), asked, _out);

        report.Fix(Trouble.MovedPages, Settings(), [new WorldEnd(100, 0, 0, 0, 0, new Hazards(), []), new WorldEnd(100, 0, Lost: 3, 0, 0, new Hazards(), [])]);

        Assert.Contains("None is known. overlap 15m instead of 0s was tried and is not enough: 3 lost.", _out.ToString());
        Assert.DoesNotContain("Use ", _out.ToString());
    }

    /// <summary>On the server itself: a pooler does not know a database created a moment ago.</summary>
    private Task<WorldEnd> LiveAsync(string paging, RehearsalSettings settings) => LiveJsonAsync(Json(Paging(paging), lateBy: 60), settings);

    private const Trouble Vanishing = Trouble.Deletions | Trouble.ShortLists | Trouble.Absences;

    private async Task<WorldEnd> LiveJsonAsync(string json, RehearsalSettings settings, Trouble trouble = Trouble.All, int seed = 1)
    {
        var host = Host(null);
        await using var database = await RehearsalDatabase.CreateAsync(PostgresTest.ListenConnectionString!, host, CancellationToken.None);
        var recipe = Twin.Rehearsed(HttpRecipe.Parse(json).Value!);
        var lived = await new RehearsedWorld(recipe, settings, new OneOwner([]), database.Connection, seed, trouble).LiveAsync(CancellationToken.None);
        Assert.True(lived.Succeeded, string.Join(" ", lived.Errors));
        return lived.Value!;
    }

    /// <summary>The command's defaults, for a third of its time: every fault still happens.</summary>
    private static RehearsalSettings Settings() => new(
        TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15), TimeSpan.FromDays(1), RehearsalSettings.DefaultKey, RehearsalSettings.DefaultVersion) { Windows = 96 };

    private static RehearsalSettings Whole() => Settings() with { Overlap = TimeSpan.Zero, HasWindow = false };

    private static async Task<List<(string Id, int Version)>> ReadAllAsync(Twin twin, HttpRecipe recipe, DateTimeOffset until, Func<Task>? betweenPages = null)
    {
        var paging = recipe.Pagination!;
        var records = new List<(string Id, int Version)>();
        const string First = "https://api.example.com/items";
        var url = paging.Type switch
        {
            PaginationType.Page => $"{First}?{paging.Param}=1",
            PaginationType.Offset => $"{First}?{paging.Param}=0",
            _ => First
        };

        // Sequential: each page says where the next one is.
        while (true)
        {
            using var request = Request(url, paging.Param);
            foreach (var (name, value) in recipe.Request.Headers)
                request.Headers.Add(name, (value == "{{window.start}}" ? Start.AddDays(-9) : until).ToString("O"));

            var (response, _) = await twin.AnswerAsync(request, CancellationToken.None);
            if (response.StatusCode != HttpStatusCode.OK)
                continue;

            using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var page = answer.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(item => (Id: item.GetProperty("id").GetString()!, Version: item.GetProperty(Twin.VersionField).GetInt32())).ToList();
            records.AddRange(page);
            var next = paging switch
            {
                { Type: PaginationType.LinkHeader } => response.Headers.TryGetValues("Link", out var links) ? links.Single().Split('<', '>')[1] : null,
                { Type: PaginationType.NextUrl } => answer.RootElement.GetProperty("next").GetString(),
                { Type: PaginationType.Cursor, From: not null } => answer.RootElement.GetProperty("next").GetString() is { } cursor ? $"{First}?{paging.Param}={cursor}" : null,
                _ when page.Count == 0 => null,
                { FromLastRecord: not null } => $"{First}?{paging.Param}={page[^1].Id}",
                { Type: PaginationType.Page } => $"{First}?{paging.Param}={int.Parse(url.Split('=')[1]) + 1}",
                _ => $"{First}?{paging.Param}={int.Parse(url.Split('=')[1]) + page.Count}"
            };
            if (next is null)
                return records;

            url = next;
            if (betweenPages is not null)
                await betweenPages();
        }
    }

    /// <summary>The page's request; a value whose name is a path goes at that place in a body instead of in the address.</summary>
    private static HttpRequestMessage Request(string url, string? param)
    {
        if (param?.StartsWith("$.", StringComparison.Ordinal) != true)
            return new HttpRequestMessage(HttpMethod.Get, url);

        var parts = url.Split('?');
        var body = parts.Length == 1 ? "null" : JsonSerializer.Serialize(parts[1].Split('=')[1]);
        body = param.Split('.')[1..].Reverse().Aggregate(body, (inner, name) => $$"""{ "{{name}}": {{inner}} }""");
        return new HttpRequestMessage(HttpMethod.Post, parts[0]) { Content = new StringContent(body) };
    }

    private sealed class Lines : IProgress<ProgressNotificationValue>
    {
        public List<string> Written { get; } = [];

        public void Report(ProgressNotificationValue value) => Written.Add(value.Message!);
    }

    private static async Task<long> DatabasesAsync()
    {
        await using var source = NpgsqlDataSource.Create(PostgresTest.ListenConnectionString!);
        await using var command = source.CreateCommand("SELECT count(*) FROM pg_database WHERE datname LIKE 'synclane_rehearsal_%'");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<int> Rehearse(string recipe, RehearseCommand.Asked asked, string? server)
    {
        await File.WriteAllTextAsync(Path.Join(_folder.FullName, "items.jsonc"), recipe);
        return await RehearseCommand.RunAsync("items.jsonc", asked, Host(server), CancellationToken.None);
    }

    private CliHost Host(string? server) => new()
    {
        Out = _out,
        Error = _error,
        Directory = _folder.FullName,
        Environment = name => name == RehearsalDatabase.Variable ? server : null
    };

    private static HttpRecipe Recipe(string paging) => Twin.Rehearsed(HttpRecipe.Parse(Json(Paging(paging))).Value!);

    private static string Paging(string type) => type switch
    {
        "page" => """{ "type": "page", "param": "page", "size": 100, "sizeParam": "limit" }""",
        "offset" => """{ "type": "offset", "param": "offset", "size": 100, "sizeParam": "limit" }""",
        "last record" => """{ "type": "cursor", "param": "after", "fromLastRecord": "id" }""",
        "next URL" => """{ "type": "nextUrl", "from": "$.next" }""",
        "Link header" => """{ "type": "linkHeader" }""",
        "page in the body" => """{ "type": "page", "param": "$.page.number", "size": 100, "sizeParam": "$.page.size" }""",
        "cursor in the body" => """{ "type": "cursor", "param": "$.page.after", "from": "$.next" }""",
        "last record in the body" => """{ "type": "cursor", "param": "$.after", "fromLastRecord": "id" }""",
        "change time" => """{ "type": "changeTime", "fromLastRecord": "updated_at", "size": 100, "sizeParam": "limit" }""",
        _ => """{ "type": "cursor", "param": "after", "from": "$.next" }"""
    };

    /// <summary>The recipe without these query parameters.</summary>
    private static string Without(string json, params string[] parameters)
    {
        var recipe = JsonNode.Parse(json)!;
        foreach (var parameter in parameters)
            recipe["request"]!["query"]!.AsObject().Remove(parameter);

        return recipe.ToJsonString();
    }

    private static string Json(string pagination, int lateBy = 0) =>
        $$$"""
        {
          "name": "example-shop/items",
          "request": {
            {{{(pagination.Contains("\"param\": \"$.", StringComparison.Ordinal) ? "\"method\": \"POST\", \"body\": { \"sort\": \"asc\" }," : "")}}}
            "url": "https://api.example.com/items",
            "query": { "since": "{{window.start}}", "until": "{{window.end}}" }
          },
          "records": "$.data.items",
          "window": { "lateBy": {{{lateBy}}} },
          "pagination": {{{pagination}}},
          "rate": { "budget": "example-shop" }
        }
        """;
}
