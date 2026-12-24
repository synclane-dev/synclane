using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SyncLane.Http;
using SyncLane.Tests.Http.Support;

namespace SyncLane.Tests.Http;

public class ChangeTimePagingTests
{
    private const string Paging = """{ "type": "changeTime", "fromLastRecord": "updated_at", "size": 3, "sizeParam": "limit" }""";
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddDays(1);

    /// <summary>
    /// An API says "changed since" and means either at or after that time, or only after it. Records of one second lie on
    /// both sides of a page's end here, and one changes after every page, which moves the ones behind it up.
    /// </summary>
    [Theory]
    [InlineData(true, "iso8601")]
    [InlineData(false, "iso8601")]
    [InlineData(true, "unix")]
    [InlineData(false, "unix")]
    [InlineData(false, "unixMilliseconds")]
    public async Task Every_record_of_the_window_is_read_though_others_change_after_every_page(bool startIncluded, string format)
    {
        // Pairs that share a second, so that a page of three always ends between two of a pair. Some lie past the window.
        var records = Enumerable.Range(0, 60).ToDictionary(n => n, n => Start + TimeSpan.FromMinutes(1) + TimeSpan.FromHours(n / 2));
        var expected = records.Where(record => record.Value < End).Select(record => record.Key).ToList();
        var changed = new Queue<int>([0, 6, 12, 20, 30]);
        var seen = new HashSet<int>();
        var api = new FakeApi((request, _) =>
        {
            var since = Read(Query(request, "since"), format);
            var page = records.Where(record => startIncluded ? record.Value >= since : record.Value > since)
                .OrderBy(record => record.Value).ThenBy(record => record.Key).Take(3).ToList();
            var answer = Answer(page.Select(record => $$"""{ "id": {{record.Key}}, "updated_at": {{Write(record.Value, format)}} }"""));
            if (changed.TryDequeue(out var moved))
                records[moved] = End.AddHours(3);

            return Task.FromResult(answer);
        });

        string? cursor = null;
        var pages = 0;

        // Sequential: each page says where the next one starts.
        do
        {
            var page = await RunAsync(api, Paging, cursor, format: format, sink: read =>
            {
                foreach (var record in read.Records.EnumerateArray())
                    seen.Add(record.GetProperty("id").GetInt32());
            });
            cursor = page.NextCursor;
        }
        while (cursor is not null && ++pages < 100);

        // Only the first record was read before it changed; the others that left the window belong to a later one.
        Assert.Empty(expected.Except(seen).Except([6, 12, 20, 30]));
        Assert.Null(cursor);
    }

    [Fact]
    public async Task The_next_page_starts_just_before_the_last_record_changed_in_the_place_the_recipe_writes_its_start()
    {
        var answers = new Queue<HttpResponseMessage>([
            Answer("2026-10-01T05:00:00Z", "2026-10-01T06:00:00Z", "2026-10-01T09:30:00.250+02:00"), Answer(), Answer()]);
        var api = new FakeApi((_, _) => Task.FromResult(answers.Dequeue()));

        var first = await RunAsync(api, Paging, cursor: null);
        await RunAsync(api, Paging, first.NextCursor);
        await RunAsync(api, Paging, first.NextCursor, query: """{ "filter": "updated_at>'{{window.start}}'" }""");

        Assert.Equal(new JobPage("2026-10-01T07:30:00.000Z", 3), first);
        Assert.Equal(
            ["?since=2026-10-01T00:00:00Z&limit=3", "?since=2026-10-01T07:30:00Z&limit=3", "?filter=updated_at>'2026-10-01T07:30:00Z'&limit=3"],
            api.Requests.Select(request => Uri.UnescapeDataString(request.RequestUri!.Query)));
    }

    /// <summary>An API that takes no end sends everything up to now. The slice stops where the next one begins.</summary>
    [Theory]
    [InlineData("2026-10-01T23:59:59Z", false)]
    [InlineData("2026-10-02T00:00:00Z", false)]     // others may have changed at that moment, and the next window's request may leave them out
    [InlineData("2026-10-02T00:00:01Z", true)]
    public async Task The_job_ends_with_the_page_that_passes_its_windows_end(string last, bool ends)
    {
        var page = await RunAsync(Page("2026-10-01T05:00:00Z", "2026-10-01T06:00:00Z", last), Paging, cursor: null);

        Assert.Equal(ends, page.NextCursor is null);
    }

    [Theory]
    [InlineData("""{ "type": "changeTime", "fromLastRecord": "updated_at", "size": 4 }""", "", true)]
    [InlineData("""{ "type": "changeTime", "fromLastRecord": "updated_at", "size": 4, "hasMore": "$.more" }""", """, "more": true""", false)]
    [InlineData("""{ "type": "changeTime", "fromLastRecord": "updated_at", "size": 3, "hasMore": "$.more" }""", """, "more": false""", true)]
    [InlineData("""{ "type": "changeTime", "fromLastRecord": "updated_at", "size": 3, "hasMore": "$.more" }""", "", false)]
    public async Task The_last_page_is_the_one_the_API_says_or_else_a_short_one(string pagination, string more, bool ends)
    {
        var api = FakeApi.Json($$"""{ "items": [{ "updated_at": "2026-10-01T05:00:00Z" }, { "updated_at": "2026-10-01T06:00:00Z" }, { "updated_at": "2026-10-01T07:00:00Z" }]{{more}} }""");

        Assert.Equal(ends, (await RunAsync(api, pagination, cursor: null)).NextCursor is null);
    }

    /// <summary>Newest first, the last record of the first page can be older than everything still unread, and paging on from it would skip that.</summary>
    [Theory]
    [InlineData("2026-10-01T09:00:00Z", "2026-10-01T08:00:00Z")]
    [InlineData("2026-10-03T09:00:00Z", "2026-10-03T08:00:00Z")]
    public async Task A_page_in_another_order_ends_the_job_and_writes_nothing(string first, string second)
    {
        var written = 0;

        var abandoned = await Assert.ThrowsAsync<JobAbandonedException>(() => RunAsync(Page(first, second), Paging, cursor: null, sink: _ => written++));

        Assert.Contains(HttpErrorCodes.PageOutOfOrder, abandoned.Message);
        Assert.Contains("updated_at, oldest first", abandoned.Message);
        Assert.Equal(0, written);
    }

    [Theory]
    [InlineData("2026-10-01T07:00:00.000Z", "2026-10-01T07:00:01Z")]   // the whole page changed in the second it started in
    [InlineData(null, "2025-01-01T00:00:00Z")]                         // the API ignores the start
    public async Task A_full_page_that_leads_no_further_ends_the_job_instead_of_repeating_it(string? cursor, string changed)
    {
        var abandoned = await Assert.ThrowsAsync<JobAbandonedException>(() => RunAsync(Page(changed, changed, changed), Paging, cursor));

        Assert.Contains(HttpErrorCodes.PageNotAdvancing, abandoned.Message);
    }

    /// <summary>Read as UTC, a time that is hours ahead of it would skip those hours, and nothing would fail.</summary>
    [Theory]
    [InlineData("\"2026-10-01T07:00:00\"", "iso8601")]
    [InlineData("\"2026-10-01\"", "iso8601")]
    [InlineData("1790812800", "iso8601")]
    [InlineData("null", "iso8601")]
    [InlineData("1790812800000", "unix")]
    [InlineData("1e25", "unix")]
    [InlineData("-1e25", "unixMilliseconds")]
    [InlineData("true", "unix")]
    public async Task A_change_time_that_can_be_read_two_ways_or_none_ends_the_job(string changed, string format)
    {
        var api = FakeApi.Json($$"""{ "items": [{ "updated_at": {{changed}} }] }""");

        var abandoned = await Assert.ThrowsAsync<JobAbandonedException>(() => RunAsync(api, Paging, cursor: null, format: format));

        Assert.Contains(HttpErrorCodes.CursorValueInvalid, abandoned.Message);
        Assert.Contains("pagination.fromLastRecord", abandoned.Message);
    }

    /// <summary>With only a has-more flag to go by, an API that leaves an empty list out leaves the flag out too.</summary>
    [Fact]
    public async Task An_answer_that_is_an_empty_object_is_the_last_page() =>
        Assert.Equal(new JobPage(null, 0),
            await RunAsync(FakeApi.Json("{}"), """{ "type": "changeTime", "fromLastRecord": "updated_at", "hasMore": "$.more" }""", cursor: null));

    [Fact]
    public async Task A_cursor_of_another_paging_type_ends_the_job()
    {
        var abandoned = await Assert.ThrowsAsync<JobAbandonedException>(() => RunAsync(Page(), Paging, cursor: "5"));

        Assert.Contains(HttpErrorCodes.CursorUnreadable, abandoned.Message);
    }

    [Theory]
    [InlineData("""{ "type": "changeTime", "size": 100 }""", "{{window.start}}", "iso8601", "fromLastRecord")]
    [InlineData("""{ "type": "changeTime", "fromLastRecord": "updated_at" }""", "{{window.start}}", "iso8601", "size")]
    [InlineData("""{ "type": "changeTime", "fromLastRecord": "updated_at", "size": 100, "param": "since" }""", "{{window.start}}", "iso8601", "param")]
    [InlineData("""{ "type": "changeTime", "fromLastRecord": "updated_at", "size": 100, "order": "forward" }""", "{{window.start}}", "iso8601", "order")]
    [InlineData("""{ "type": "changeTime", "fromLastRecord": "updated_at", "size": 100 }""", "{{window.end}}", "iso8601", "type")]
    [InlineData("""{ "type": "changeTime", "fromLastRecord": "updated_at", "size": 100 }""", "{{window.start}}", "date", "type")]
    public void A_recipe_that_cannot_page_by_change_time_is_refused_with_the_field_named(string pagination, string since, string format, string field)
    {
        var result = HttpRecipe.Parse(Recipe(pagination, $$"""{ "since": "{{since}}" }""", format));

        var error = Assert.Single(result.Errors);
        Assert.Equal(HttpErrorCodes.PaginationInvalid, error.Code);
        Assert.Contains($"pagination.{field} ", error.Message);
    }

    private static string Recipe(string pagination, string query, string format) =>
        $$"""
        {
          "name": "test/items",
          "request": { "url": "https://api.example.com/items", "query": {{query}} },
          "records": "$.items",
          "window": { "format": "{{format}}" },
          "pagination": {{pagination}}
        }
        """;

    private static FakeApi Page(params string[] changed) => new((_, _) => Task.FromResult(Answer(changed)));

    private static HttpResponseMessage Answer(params string[] changed) => Answer(changed.Select(time => $$"""{ "updated_at": "{{time}}" }"""));

    private static HttpResponseMessage Answer(IEnumerable<string> records) =>
        FakeApi.Response(System.Net.HttpStatusCode.OK, $$"""{ "items": [{{string.Join(", ", records)}}] }""");

    private static string Query(HttpRequestMessage request, string name) =>
        request.RequestUri!.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=')).Where(pair => pair[0] == name).Select(pair => Uri.UnescapeDataString(pair[1])).Single();

    private static DateTimeOffset Read(string text, string format) => format switch
    {
        "unix" => DateTimeOffset.FromUnixTimeSeconds(long.Parse(text, CultureInfo.InvariantCulture)),
        "unixMilliseconds" => DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(text, CultureInfo.InvariantCulture)),
        _ => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture)
    };

    private static string Write(DateTimeOffset time, string format) => format switch
    {
        "unix" => time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
        "unixMilliseconds" => time.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        _ => JsonSerializer.Serialize(time)
    };

    private static async Task<JobPage> RunAsync(
        FakeApi api, string pagination, string? cursor, string query = """{ "since": "{{window.start}}" }""", string format = "iso8601", Action<RecordPage>? sink = null)
    {
        var services = new ServiceCollection();
        services.AddSyncLaneHttp(http => http.Recipe("items", Recipe(pagination, query, format)).WriteTo((page, _) =>
        {
            sink?.Invoke(page);
            return Task.CompletedTask;
        }));
        services.AddHttpClient(HttpSource.ClientName).ConfigurePrimaryHttpMessageHandler(() => api);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var job = new Job
        {
            Id = 1,
            Queue = "shops",
            Owner = "shop-7",
            Lane = "shop-7",
            Type = "items",
            Mode = JobMode.Initial,
            Status = JobStatus.Running,
            WindowStart = Start,
            WindowEnd = End,
            Cursor = cursor,
            AttemptCount = 1
        };

        return await scope.ServiceProvider.GetRequiredService<HttpRecipeHandler>().RunPageAsync(job, CancellationToken.None);
    }
}
