using System.Globalization;
using System.Net;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using SyncLane.Http;
using SyncLane.Tests.Http.Support;

namespace SyncLane.Tests.Http;

/// <summary>A window paged by number, read against a list whose records leave it while the job pages.</summary>
public class BackwardPagingTests
{
    private const string ByPage = """{ "type": "page", "param": "page", "size": 5, "sizeParam": "limit" }""";
    private const string ByPageForward = """{ "type": "page", "param": "page", "size": 5, "sizeParam": "limit", "order": "forward" }""";
    private const string ByPageWithoutSize = """{ "type": "page", "param": "page", "start": 0 }""";
    private const string ByOffset = """{ "type": "offset", "param": "offset", "size": 5, "sizeParam": "limit" }""";

    [Theory]
    [InlineData(ByPage)]
    [InlineData(ByPageWithoutSize)]
    [InlineData(ByOffset)]
    public async Task History_read_backward_skips_no_record_while_others_leave_the_window(string pagination)
    {
        for (var records = 0; records <= 90; records++)
        {
            var api = new ShrinkingList(records, seed: records, leavesPerRequest: 2);

            var read = await ReadAsync(api, pagination);

            // A record that left was changed, and the recurring window it moved to reads it.
            Assert.Empty(api.Left.Except(read.Ids));
        }
    }

    [Fact]
    public async Task History_read_forward_skips_the_records_that_move_up()
    {
        var api = new ShrinkingList(200, seed: 1, leavesPerRequest: 2);

        var read = await ReadAsync(api, ByPageForward);

        Assert.NotEmpty(api.Left.Except(read.Ids));
    }

    [Fact]
    public async Task Finding_the_last_page_costs_a_few_requests_however_long_the_history()
    {
        foreach (var pages in new[] { 1, 2, 3, 7, 8, 9, 100, 365, 900 })
        {
            var api = new ShrinkingList(pages * 5 - 1, seed: 0, leavesPerRequest: 0);

            var read = await ReadAsync(api, ByPage);

            Assert.Equal(pages * 5 - 1, read.Ids.Count);
            Assert.InRange(read.Requests, pages, pages + 2 * Math.Ceiling(Math.Log2(pages)) + 1);
        }
    }

    [Fact]
    public async Task The_pages_are_asked_for_by_doubling_then_halving_then_back_to_the_first()
    {
        var api = new ShrinkingList(28, seed: 0, leavesPerRequest: 0);

        var read = await ReadAsync(api, ByPage);

        Assert.Equal([1, 2, 4, 8, 6, 5, 4, 3, 2, 1], api.Pages);
        Assert.Equal(["find:1:", "find:2:", "find:4:", "find:4:8", "find:4:6", "down:4", "down:3", "down:2", "down:1"], read.Cursors);
    }

    [Theory]
    [InlineData("find:4:8", 6)]
    [InlineData("down:3", 3)]
    public async Task After_a_failed_attempt_reading_backward_goes_on_from_its_page(string cursor, int page)
    {
        var api = new ShrinkingList(28, seed: 0, leavesPerRequest: 0);

        await RunAsync(api, ByPage, Job(cursor) with { AttemptCount = 2 });

        Assert.Equal([page], api.Pages);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.OK)]     // answers without the list
    public async Task An_api_that_refuses_pages_past_the_end_is_read_whole(HttpStatusCode pastEnd)
    {
        var api = new ShrinkingList(48, seed: 0, leavesPerRequest: 0) { LastAllowed = 10, PastEnd = pastEnd };

        var read = await ReadAsync(api, ByPage);

        Assert.Equal(48, read.Ids.Count);
    }

    [Fact]
    public async Task A_depth_limit_abandons_the_job_instead_of_completing_it_without_the_records_behind()
    {
        // Ten pages of records, and the API refuses to go past the seventh.
        var api = new ShrinkingList(48, seed: 0, leavesPerRequest: 0) { LastAllowed = 7, PastEnd = HttpStatusCode.BadRequest };

        var thrown = await Assert.ThrowsAsync<JobAbandonedException>(() => ReadAsync(api, ByPage));

        Assert.StartsWith(HttpErrorCodes.RequestRejected, thrown.Message);
        Assert.Equal(8, api.Pages[^1]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Refused_credentials_are_never_taken_for_the_end(HttpStatusCode status)
    {
        var api = new ShrinkingList(48, seed: 0, leavesPerRequest: 0) { LastAllowed = 3, PastEnd = status };

        await Assert.ThrowsAsync<JobAbandonedException>(() => ReadAsync(api, ByPage));
    }

    [Fact]
    public async Task An_api_that_ignores_the_page_is_found_out_after_a_few_requests()
    {
        var api = new ShrinkingList(48, seed: 0, leavesPerRequest: 0) { IgnoresPage = true };

        var thrown = await Assert.ThrowsAsync<JobAbandonedException>(() => ReadAsync(api, ByPage));

        Assert.StartsWith(HttpErrorCodes.TooManyPages, thrown.Message);
        Assert.InRange(api.Pages.Count, 1, 12);
    }

    [Fact]
    public async Task History_just_under_the_page_limit_is_read_whole()
    {
        var api = new ShrinkingList(99 * 5 + 1, seed: 0, leavesPerRequest: 0);

        var read = await ReadAsync(api, ByPage, maxPages: 100);

        Assert.Equal(99 * 5 + 1, read.Ids.Count);
        Assert.InRange(api.Pages.Max(), 1, 100);
    }

    [Theory]
    [InlineData(JobMode.Recurring, true, ByPage, "{{window.end}}")]
    [InlineData(JobMode.Manual, true, ByPage, "{{window.end}}")]
    [InlineData(JobMode.Initial, false, ByPage, "always")]
    [InlineData(JobMode.Initial, true, ByPageForward, "{{window.end}}")]
    [InlineData(JobMode.Initial, true, ByPage, "always")]     // the API does not end the list, so records can enter it
    public async Task Other_jobs_and_lists_the_api_does_not_end_are_read_forward(JobMode mode, bool windowed, string pagination, string until)
    {
        var job = Job(cursor: null) with { Mode = mode };
        if (!windowed)
            job = job with { WindowStart = null, WindowEnd = null };

        var page = await RunAsync(new ShrinkingList(28, seed: 0, leavesPerRequest: 0), pagination, job, until: until);

        Assert.Equal("2", page.NextCursor);
    }

    [Theory]
    [InlineData("recurring:2026-01-02T15:50:00Z/2026-01-01T00:00:00Z", "find:1:")]     // an older part of a long window
    [InlineData("recurring:2026-01-02T15:50:00Z", "2")]                                // the next window reads it again
    public async Task Of_a_recurring_window_cut_in_parts_the_ones_read_once_are_read_backward(string key, string next)
    {
        var job = Job(cursor: null) with { Mode = JobMode.Recurring, DedupKey = key };

        var page = await RunAsync(new ShrinkingList(28, seed: 0, leavesPerRequest: 0), ByPage, job);

        Assert.Equal(next, page.NextCursor);
    }

    [Theory]
    [InlineData(ByPage, "3", "4")]                  // begun forward, by an earlier version or recipe
    [InlineData(ByPageForward, "down:3", "down:2")]
    [InlineData(ByPageForward, "find:2:4", "down:2")]
    public async Task A_job_keeps_the_direction_it_began_in(string pagination, string cursor, string next)
    {
        var page = await RunAsync(new ShrinkingList(cursor == "find:2:4" ? 14 : 28, seed: 0, leavesPerRequest: 0), pagination, Job(cursor));

        Assert.Equal(next, page.NextCursor);
    }

    [Theory]
    [InlineData("find:")]
    [InlineData("find:x:8")]
    [InlineData("find:8:4")]
    [InlineData("find:4:x")]
    [InlineData("down:0")]
    [InlineData("down:-1")]
    public async Task A_cursor_that_cannot_be_read_abandons_before_anything_is_sent(string cursor)
    {
        var api = new ShrinkingList(28, seed: 0, leavesPerRequest: 0);

        var thrown = await Assert.ThrowsAsync<JobAbandonedException>(() => RunAsync(api, ByPage, Job(cursor)));

        Assert.StartsWith(HttpErrorCodes.CursorUnreadable, thrown.Message);
        Assert.Empty(api.Pages);
    }

    [Theory]
    [InlineData("""{ "type": "cursor", "param": "c", "from": "$.next", "order": "forward" }""")]
    [InlineData("""{ "type": "nextUrl", "from": "$.next", "order": "backward" }""")]
    [InlineData("""{ "type": "linkHeader", "order": "forward" }""")]
    public void An_order_applies_to_numbered_paging_only(string pagination)
    {
        var result = HttpRecipe.Parse(Recipe(pagination));

        Assert.Contains(result.Errors, error => error.Code == HttpErrorCodes.PaginationInvalid && error.Message.Contains("pagination.order "));
    }

    private static string Recipe(string pagination, string until = "{{window.end}}") =>
        $$"""
        {
          "name": "test/items",
          "request": { "url": "https://api.example.com/items", "query": { "until": "{{until}}" } },
          "records": "$.items",
          "pagination": {{pagination}}
        }
        """;

    private static Job Job(string? cursor) => new()
    {
        Id = 1,
        Queue = "shops",
        Owner = "shop-7",
        Lane = "shop-7",
        Type = "items",
        Mode = JobMode.Initial,
        Status = JobStatus.Running,
        WindowStart = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        WindowEnd = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
        Cursor = cursor,
        AttemptCount = 1
    };

    private static async Task<(HashSet<int> Ids, int Requests, List<string> Cursors)> ReadAsync(ShrinkingList api, string pagination, int maxPages = 1000)
    {
        var ids = new HashSet<int>();
        var cursors = new List<string>();
        await using var provider = Services(api, pagination, "{{window.end}}", maxPages, ids);
        await using var scope = provider.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<HttpRecipeHandler>();
        var job = Job(cursor: null);

        // Sequential: each page starts from the cursor of the one before it.
        while (true)
        {
            var page = await handler.RunPageAsync(job, CancellationToken.None);
            if (page.NextCursor is not { } next)
                return (ids, api.Pages.Count, cursors);

            cursors.Add(next);
            job = job with { Cursor = next };
        }
    }

    private static async Task<JobPage> RunAsync(ShrinkingList api, string pagination, Job job, string until = "{{window.end}}")
    {
        await using var provider = Services(api, pagination, until, 1000, []);
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<HttpRecipeHandler>().RunPageAsync(job, CancellationToken.None);
    }

    private static ServiceProvider Services(ShrinkingList api, string pagination, string until, int maxPages, HashSet<int> ids)
    {
        var services = new ServiceCollection();
        services.AddSyncLaneHttp(http =>
        {
            http.MaxPagesPerJob = maxPages;
            http.Recipe("items", Recipe(pagination, until)).WriteTo((page, _) =>
            {
                ids.UnionWith(page.Records.EnumerateArray().Select(record => record.GetInt32()));
                return Task.CompletedTask;
            });
        });
        services.AddHttpClient(HttpSource.ClientName).ConfigurePrimaryHttpMessageHandler(() => new FakeApi((request, _) => Task.FromResult(api.Answer(request))));
        return services.BuildServiceProvider();
    }

    /// <summary>A window's records in a fixed order, some of which leave it after every request, as records that change do.</summary>
    private sealed class ShrinkingList(int records, int seed, int leavesPerRequest)
    {
        private const int Size = 5;

        private readonly Random _random = new(seed);
        private readonly List<int> _records = [.. Enumerable.Range(1, records)];

        /// <summary>The records still in the window.</summary>
        public IReadOnlyList<int> Left => _records;

        /// <summary>The pages asked for, the first being 1.</summary>
        public List<int> Pages { get; } = [];

        public int LastAllowed { get; init; } = int.MaxValue;

        public HttpStatusCode PastEnd { get; init; }

        public bool IgnoresPage { get; init; }

        public HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var page = query["offset"] is { } offset ? Number(offset) / Size + 1 : Number(query["page"]!) + (query["limit"] is null ? 1 : 0);
            Pages.Add(page);
            if (page > LastAllowed)
                return FakeApi.Response(PastEnd);

            var items = _records.Skip(IgnoresPage ? 0 : (page - 1) * Size).Take(Size).ToList();
            for (var left = 0; left < leavesPerRequest && _records.Count > 0; left++)
                _records.RemoveAt(_random.Next(_records.Count));

            return FakeApi.Response(HttpStatusCode.OK, $$"""{ "items": [{{string.Join(", ", items)}}] }""");
        }

        private static int Number(string text) => int.Parse(text, CultureInfo.InvariantCulture);
    }
}
