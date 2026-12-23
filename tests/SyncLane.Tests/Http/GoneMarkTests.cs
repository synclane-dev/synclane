using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SyncLane.Http;
using SyncLane.Tests.Support;

namespace SyncLane.Tests.Http;

/// <summary>
/// <c>MarkGone</c>: what a table says about records an API's list no longer has, and everything that must not make it
/// say so. Whole worlds of it are lived in <see cref="Cli.RehearsalTests"/>.
/// </summary>
public class GoneMarkTests : PostgresTest
{
    private const string Two = """[{ "id": 1, "total": 10 }, { "id": 2, "total": 20 }]""";
    private const string One = """[{ "id": 1, "total": 10 }]""";

    private readonly ManualClock _clock = new(Noon);
    private readonly LogLines _log = new();
    private readonly List<IAsyncDisposable> _open = [];
    private long _job;

    [PostgresFact]
    public async Task A_record_is_marked_once_three_runs_in_a_row_missed_it_and_its_row_stays()
    {
        var sink = Sink();
        await RunAsync(sink, Two);

        await RunAsync(sink, One);
        await RunAsync(sink, One);
        Assert.Empty(await GoneAsync());

        await RunAsync(sink, One);

        Assert.Equal(["shop-7/2"], await GoneAsync());
        Assert.Equal(2, await CountAsync("orders"));
        Assert.Equal(0, await CountAsync("orders_reading"));
        Assert.Contains(_log.Lines, line => line.Text.Contains("1 records of", StringComparison.Ordinal) && line.Text.Contains("gone_at", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task A_list_read_every_minute_marks_nothing_before_an_hour_has_passed()
    {
        var sink = Sink();
        await RunAsync(sink, Two);

        // Sequential: one run after another.
        for (var run = 0; run < 60; run++)
            await RunAsync(sink, One, TimeSpan.FromMinutes(1));

        Assert.Empty(await GoneAsync());
        await RunAsync(sink, One, TimeSpan.FromMinutes(1));
        Assert.Equal(["shop-7/2"], await GoneAsync());
    }

    [PostgresFact]
    public async Task A_record_seen_again_starts_over()
    {
        var sink = Sink();

        // Sequential: one run after another.
        foreach (var list in new[] { Two, One, One, Two, One, One })
            await RunAsync(sink, list);

        Assert.Empty(await GoneAsync());
    }

    [PostgresFact]
    public async Task A_record_that_comes_back_loses_the_mark_and_an_older_copy_does_not_replace_its_content()
    {
        var sink = Sink(options => options.VersionedBy("$.v").MarkGone());

        // Sequential: one run after another.
        foreach (var list in new[] { """[{ "id": 1, "v": 5 }, { "id": 2, "v": 5 }]""", """[{ "id": 1, "v": 5 }]""", """[{ "id": 1, "v": 5 }]""", """[{ "id": 1, "v": 5 }]""" })
            await RunAsync(sink, list);

        Assert.Equal(["shop-7/2"], await GoneAsync());
        await RunAsync(sink, """[{ "id": 1, "v": 5 }, { "id": 2, "v": 4 }]""");

        Assert.Empty(await GoneAsync());
        Assert.Equal(["shop-7/2"], await KeysAsync("(record ->> 'v')::int = 5 AND missing_runs = 0 AND missing_since IS NULL AND key = '2'"));
        Assert.Equal(2, await CountAsync($"orders WHERE changed_at < '{Noon.AddHours(2):O}'"));
    }

    [PostgresFact]
    public async Task A_run_that_misses_more_than_is_believable_marks_nothing_and_says_so()
    {
        var sink = Sink();
        await RunAsync(sink, Records(1, 100));

        // Sequential: one run after another.
        for (var run = 0; run < 4; run++)
            await RunAsync(sink, Records(1, 79));

        Assert.Empty(await KeysAsync("missing_since IS NOT NULL"));
        Assert.Contains(_log.Lines, line => line.Text.Contains("21 of the owner's 100 records", StringComparison.Ordinal));

        // Twenty are believed, whatever their share.
        await RunAsync(sink, Records(1, 80));
        Assert.Equal(20, (await KeysAsync("missing_since IS NOT NULL")).Count);
    }

    [PostgresTheory]
    [InlineData(0.02, 0)]
    [InlineData(1, 2)]
    public async Task An_empty_list_is_believed_only_when_asked_to(double atMost, int gone)
    {
        var sink = Sink(options => options.MarkGone(atMost));
        await RunAsync(sink, Two);

        // Sequential: one run after another.
        for (var run = 0; run < 3; run++)
            await RunAsync(sink, "[]");

        Assert.Equal(gone, (await GoneAsync()).Count);
    }

    [PostgresFact]
    public async Task A_reading_says_nothing_when_one_of_its_pages_is_not_known()
    {
        var sink = Sink();
        await RunAsync(sink, Records(1, 6));

        // Sequential: one run after another. Another process, one without marks, wrote the second page.
        for (var run = 0; run < 4; run++)
        {
            _clock.Advance(TimeSpan.FromHours(1));
            var job = ++_job;
            await sink.WriteAsync(Page(job, Records(1, 2), before: 0, last: false), CancellationToken.None);
            await sink.WriteAsync(Page(job, Records(5, 6), before: 4, last: true), CancellationToken.None);
        }

        Assert.Empty(await KeysAsync("missing_since IS NOT NULL"));
    }

    [PostgresFact]
    public async Task Pages_of_one_reading_count_together_even_when_one_is_written_twice()
    {
        var sink = Sink();
        await RunAsync(sink, Records(1, 6));

        // Sequential: one run after another.
        for (var run = 0; run < 3; run++)
        {
            _clock.Advance(TimeSpan.FromHours(1));
            var job = ++_job;
            await sink.WriteAsync(Page(job, Records(1, 2), before: 0, last: false), CancellationToken.None);
            await sink.WriteAsync(Page(job, Records(3, 4), before: 2, last: false), CancellationToken.None);
            await sink.WriteAsync(Page(job, Records(3, 4), before: 2, last: false), CancellationToken.None);
            await sink.WriteAsync(Page(job, Records(5, 5), before: 4, last: true), CancellationToken.None);
        }

        Assert.Equal(["shop-7/6"], await GoneAsync());
    }

    [PostgresTheory]
    [InlineData("enqueued by hand")]
    [InlineData("with a window")]
    [InlineData("paged by place")]
    public async Task A_run_that_may_not_have_read_the_whole_list_marks_nothing(string kind)
    {
        var sink = Sink();
        await RunAsync(sink, Two);

        // Sequential: one run after another.
        for (var run = 0; run < 4; run++)
        {
            await RunAsync(sink, One, change: kind switch
            {
                "enqueued by hand" => job => job with { Mode = JobMode.Manual },
                "with a window" => job => job with { WindowStart = Noon, WindowEnd = Noon.AddDays(1) },
                _ => null
            }, byPlace: kind == "paged by place");
        }

        Assert.Empty(await KeysAsync("missing_since IS NOT NULL"));
        Assert.Equal(0, await CountAsync("orders_reading"));
    }

    [PostgresFact]
    public async Task One_owners_list_says_nothing_about_anothers()
    {
        var sink = Sink();
        await RunAsync(sink, Two);
        await RunAsync(sink, Two, change: job => job with { Owner = "shop-8" });

        // Sequential: one run after another.
        for (var run = 0; run < 3; run++)
            await RunAsync(sink, One, change: job => job with { Owner = "shop-8" });

        Assert.Equal(["shop-8/2"], await GoneAsync());
    }

    /// <summary>A process froze with its answer in hand. What was written after it asked cannot have been in the answer.</summary>
    [PostgresFact]
    public async Task A_record_written_after_the_list_was_asked_for_is_not_missing_from_it()
    {
        var sink = Sink();
        await RunAsync(sink, One);
        var asked = _clock.GetUtcNow();
        await RunAsync(sink, Two);

        await sink.WriteAsync(Page(++_job, One, 0, last: true, asked: asked), CancellationToken.None);

        Assert.Empty(await KeysAsync("missing_since IS NOT NULL"));
    }

    [PostgresFact]
    public async Task A_table_that_has_rows_gets_what_marks_need_and_keeps_them()
    {
        await RunAsync(Sink(_ => { }), Two);
        var sink = Sink();

        // Sequential: one run after another.
        for (var run = 0; run < 3; run++)
            await RunAsync(sink, One);

        Assert.Equal(["shop-7/2"], await GoneAsync());
    }

    [PostgresFact]
    public async Task With_create_schema_off_records_are_written_and_marks_wait_for_the_migration()
    {
        await ExecuteAsync(PostgresSinkSchema.Script(Schema, "orders"));
        await RunAsync(Sink(createSchema: false), Two);

        Assert.Equal(2, await CountAsync("orders"));
        Assert.Contains(_log.Lines, line => line.Text.Contains("markGone: true", StringComparison.Ordinal));

        await ExecuteAsync(PostgresSinkSchema.Script(Schema, "orders", markGone: true));
        var sink = Sink(createSchema: false);

        // Sequential: one run after another.
        for (var run = 0; run < 3; run++)
            await RunAsync(sink, One);

        Assert.Equal(["shop-7/2"], await GoneAsync());
    }

    public override async Task DisposeAsync()
    {
        await Task.WhenAll(_open.Select(sinks => sinks.DisposeAsync().AsTask()));
        await base.DisposeAsync();
    }

    private static string Records(int from, int to) =>
        JsonSerializer.Serialize(Enumerable.Range(from, to - from + 1).Select(id => new { id }));

    private IRecordSink Sink(Action<PostgresSinkOptions>? configure = null, bool createSchema = true)
    {
        var options = new PostgresSinkOptions("orders");
        (configure ?? (table => table.MarkGone()))(options);
        Assert.Empty(options.Validate("orders"));

        var sinks = new PostgresSinks(new SyncLaneOptions { ConnectionString = ConnectionString!, Schema = Schema, CreateSchema = createSchema }, _clock, new LoggerFactory([_log]));
        _open.Add(sinks);
        return sinks.For(options);
    }

    /// <summary>One run of the job, an hour after the last one unless told otherwise, that reads this list in one page.</summary>
    private Task RunAsync(IRecordSink sink, string list, TimeSpan? after = null, Func<Job, Job>? change = null, bool byPlace = false)
    {
        _clock.Advance(after ?? TimeSpan.FromHours(1));
        return sink.WriteAsync(Page(++_job, list, 0, last: true, change: change, byPlace: byPlace), CancellationToken.None);
    }

    private RecordPage Page(long id, string records, long before, bool last, DateTimeOffset? asked = null, Func<Job, Job>? change = null, bool byPlace = false)
    {
        var job = new Job
        {
            Id = id, Queue = "shops", Owner = "shop-7", Lane = "shop-7", Type = "orders", Mode = JobMode.Recurring, Status = JobStatus.Running, ProcessedCount = before
        };
        return new RecordPage(change?.Invoke(job) ?? job, "test/orders", JsonDocument.Parse(records).RootElement)
        {
            AskedAt = asked ?? _clock.GetUtcNow(), IsLast = last, ByPlace = byPlace
        };
    }

    private Task<List<string>> GoneAsync() => KeysAsync("gone_at IS NOT NULL");

    private async Task<List<string>> KeysAsync(string condition)
    {
        await using var source = Npgsql.NpgsqlDataSource.Create(ConnectionString!);
        await using var command = source.CreateCommand($"SELECT coalesce(array_agg(owner || '/' || key ORDER BY owner, key), '{{}}') FROM {Schema}.orders WHERE {condition}");
        return [.. (string[])(await command.ExecuteScalarAsync())!];
    }

    private async Task<long> CountAsync(string from)
    {
        await using var source = Npgsql.NpgsqlDataSource.Create(ConnectionString!);
        await using var command = source.CreateCommand($"SELECT count(*) FROM {Schema}.{from}");
        return (long)(await command.ExecuteScalarAsync())!;
    }
}

public class GoneMarkSettingsTests
{
    private const string Whole = """{ "name": "test/orders", "request": { "url": "https://api.example.com/orders" } }""";
    private const string Numbered = """{ "name": "test/orders", "request": { "url": "https://api.example.com/orders" }, "pagination": { "type": "page", "param": "page" } }""";
    private const string Windowed = """{ "name": "test/orders", "request": { "url": "https://api.example.com/orders", "query": { "since": "{{window.start}}" } } }""";

    [Theory]
    [InlineData(Whole, 0, "a share above 0")]
    [InlineData(Whole, 1.5, "a share above 0")]
    [InlineData(Numbered, 0.02, "paging by number or offset")]
    [InlineData(Windowed, 0.02, "Snapshot(...)")]
    public void MarkGone_is_refused_where_it_could_not_be_right(string recipe, double atMost, string said) =>
        Refused(http => http.Recipe("orders", recipe).WriteToPostgres("orders", table => table.MarkGone(atMost)), said);

    [Fact]
    public void MarkGone_is_refused_with_keys_of_content_and_with_a_name_too_long() => Refused(
        http => http.Recipe("orders", Whole).WriteToPostgres(new string('a', 60), table => table.KeyedByContent().MarkGone()), "at most 55 characters", "KeyedByContent");

    [Fact]
    public void MarkGone_is_refused_on_a_table_two_job_types_write_to() => Refused(http =>
    {
        http.Recipe("open", Whole).WriteToPostgres("orders", table => table.MarkGone());
        http.Recipe("closed", Whole).WriteToPostgres("orders");
    }, "Give each its own table");

    [Theory]
    [InlineData("https://api.example.com/orders?page=3&per_page=100", true)]
    [InlineData("https://api.example.com/orders?per_page=100&page%5Bnumber%5D=3", true)]
    [InlineData("https://api.example.com/orders?limit=100&offset=200", true)]
    [InlineData("https://api.example.com/orders?page_size=100&page_info=aB3x", false)]
    [InlineData("https://api.example.com/orders?limit=100&since_id=4711", false)]
    [InlineData("https://api.example.com/orders?per_page=100&after=4711", false)]
    [InlineData(null, false)]
    public void A_link_that_holds_a_page_number_is_known_by_it(string? cursor, bool place)
    {
        var link = new HttpRecipe { Name = "test/orders", Request = new() { Url = "https://api.example.com/orders" }, Pagination = new() { Type = PaginationType.LinkHeader } };

        Assert.Equal(place, PagePlaces.Has(link, cursor));
    }

    [Theory]
    [InlineData("page", "2", true)]
    [InlineData("page_token", "2", true)]
    [InlineData("page_token", "aB3x", false)]
    [InlineData("cursor", "4711", false)]
    public void So_is_a_cursor(string param, string cursor, bool place)
    {
        var recipe = new HttpRecipe { Name = "test/orders", Request = new() { Url = "https://api.example.com/orders" }, Pagination = new() { Type = PaginationType.Cursor, Param = param, From = "$.next" } };

        Assert.Equal(place, PagePlaces.Has(recipe, cursor));
    }

    private static void Refused(Action<HttpSourceOptions> register, params string[] said)
    {
        var thrown = Assert.Throws<SyncLaneException>(() => new ServiceCollection().AddSyncLaneHttp(register));

        Assert.All(thrown.Errors, error => Assert.Equal(HttpErrorCodes.SinkSettingInvalid, error.Code));
        Assert.Equal(said.Length, thrown.Errors.Count);
        Assert.All(said.Zip(thrown.Errors), pair => Assert.Contains(pair.First, pair.Second.Message));
    }
}
