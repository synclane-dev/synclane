using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SyncLane.Http;
using SyncLane.Tests.Http.Support;

namespace SyncLane.Tests.Http;

/// <summary>Paging values that go in the JSON body: the parameter is then a path in it, such as <c>$.page.after</c>.</summary>
public class BodyPagingTests
{
    private const string Filter = """{ "query": { "since": "{{window.start}}" }, "sort": ["asc"] }""";

    [Fact]
    public async Task A_cursor_goes_in_the_body_and_the_first_page_has_none()
    {
        const string pagination = """{ "type": "cursor", "param": "$.cursor", "from": "$.cursor", "size": 100, "sizeParam": "$.limit" }""";

        var first = await RunAsync(pagination, Filter, cursor: null, """{ "items": [1], "cursor": "a+b\"c" }""");
        var second = await RunAsync(pagination, Filter, first.Page.NextCursor, """{ "items": [2], "cursor": "def" }""");
        var last = await RunAsync(pagination, Filter, second.Page.NextCursor, """{ "items": [3] }""");

        AssertJson("""{ "query": { "since": "2026-10-01T00:00:00Z" }, "sort": ["asc"], "limit": 100 }""", first.Body);
        AssertJson("""{ "query": { "since": "2026-10-01T00:00:00Z" }, "sort": ["asc"], "limit": 100, "cursor": "a+b\"c" }""", second.Body);
        AssertJson("""{ "query": { "since": "2026-10-01T00:00:00Z" }, "sort": ["asc"], "limit": 100, "cursor": "def" }""", last.Body);
        Assert.Null(last.Page.NextCursor);
        Assert.All([first, second, last], sent => Assert.Equal("https://api.example.com/items", sent.Url));
    }

    [Theory]
    [InlineData("12345", "12345")]
    [InlineData("\"12345\"", "\"12345\"")]
    public async Task A_cursor_goes_back_with_the_type_it_came_with(string given, string sent)
    {
        const string pagination = """{ "type": "cursor", "param": "$.after", "fromLastRecord": "id" }""";

        var first = await RunAsync(pagination, "{}", cursor: null, $$"""{ "items": [{ "id": {{given}} }] }""");
        var second = await RunAsync(pagination, "{}", first.Page.NextCursor, """{ "items": [] }""");

        AssertJson($$"""{ "after": {{sent}} }""", second.Body);
        Assert.Null(second.Page.NextCursor);
    }

    [Theory]
    [InlineData("""{ "type": "page", "param": "$.page.number", "size": 2, "sizeParam": "$.page.size" }""", null, """{ "page": { "size": 2, "number": 1 } }""", "2")]
    [InlineData("""{ "type": "page", "param": "$.page.number", "size": 2, "sizeParam": "$.page.size" }""", "7", """{ "page": { "size": 2, "number": 7 } }""", "8")]
    [InlineData("""{ "type": "offset", "param": "$.offset", "size": 2 }""", "4", """{ "offset": 4 }""", "6")]
    [InlineData("""{ "type": "offset", "param": "$.offset", "size": 2 }""", null, """{ "offset": 0 }""", "2")]
    public async Task Page_numbers_and_offsets_are_numbers_and_missing_objects_are_made(string pagination, string? cursor, string body, string next)
    {
        var sent = await RunAsync(pagination, "{}", cursor, """{ "items": [1, 2] }""");

        AssertJson(body, sent.Body);
        Assert.Equal(next, sent.Page.NextCursor);
    }

    [Fact]
    public async Task The_size_can_be_in_the_query_and_the_cursor_in_the_body_and_the_other_way_round()
    {
        var one = await RunAsync("""{ "type": "cursor", "param": "$.after", "from": "$.next", "size": 5, "sizeParam": "limit" }""", "{}", "\"x\"", """{ "items": [] }""");
        var other = await RunAsync("""{ "type": "cursor", "param": "after", "from": "$.next", "size": 5, "sizeParam": "$.limit" }""", "{}", "x", """{ "items": [] }""");

        Assert.Equal(("https://api.example.com/items?limit=5", """{"after":"x"}"""), (one.Url, one.Body));
        Assert.Equal(("https://api.example.com/items?after=x", """{"limit":5}"""), (other.Url, other.Body));
    }

    /// <summary>GraphQL clients write the variables they do not use yet as null, or leave them all out as null.</summary>
    [Theory]
    [InlineData("""{ "query": "query($after: String) { x }", "variables": { "after": null, "kind": "a" } }""", """{ "query": "query($after: String) { x }", "variables": { "after": "c1", "kind": "a" } }""")]
    [InlineData("""{ "query": "query($after: String) { x }", "variables": null }""", """{ "query": "query($after: String) { x }", "variables": { "after": "c1" } }""")]
    public async Task A_null_in_the_body_is_the_place_of_the_cursor(string body, string sent)
    {
        const string pagination = """{ "type": "cursor", "param": "$.variables.after", "from": "$.end", "hasMore": "$.more" }""";

        var first = await RunAsync(pagination, body, cursor: null, """{ "items": [1], "end": "c1", "more": true }""");
        var second = await RunAsync(pagination, body, first.Page.NextCursor, """{ "items": [1], "end": "c2", "more": false }""");

        AssertJson(body, first.Body);
        AssertJson(sent, second.Body);
        Assert.Null(second.Page.NextCursor);
    }

    [Fact]
    public async Task Paging_by_change_time_moves_the_start_in_the_body_and_sends_the_size_there()
    {
        const string pagination = """{ "type": "changeTime", "fromLastRecord": "at", "size": 1, "sizeParam": "$.limit" }""";

        var first = await RunAsync(pagination, Filter, cursor: null, """{ "items": [{ "at": "2026-10-01T09:00:00Z" }] }""");
        var second = await RunAsync(pagination, Filter, first.Page.NextCursor, """{ "items": [] }""");

        AssertJson("""{ "query": { "since": "2026-10-01T08:59:59Z" }, "sort": ["asc"], "limit": 1 }""", second.Body);
    }

    [Fact]
    public async Task The_same_cursor_twice_abandons_the_job() =>
        Assert.StartsWith(HttpErrorCodes.PageRepeated, (await Assert.ThrowsAsync<JobAbandonedException>(() =>
            RunAsync("""{ "type": "cursor", "param": "$.after", "from": "$.next" }""", "{}", "\"same\"", """{ "items": [1], "next": "same" }"""))).Message);

    /// <summary>One the recipe saved while it still sent its cursor in the query, or one somebody edited, never becomes part of a body.</summary>
    [Theory]
    [InlineData("abc")]
    [InlineData("""{ "admin": true }""")]
    [InlineData("""x", "admin": "y""")]
    [InlineData("true")]
    [InlineData("")]
    public async Task A_saved_cursor_that_is_not_a_JSON_string_or_number_abandons_the_job(string cursor) =>
        Assert.StartsWith(HttpErrorCodes.CursorUnreadable, (await Assert.ThrowsAsync<JobAbandonedException>(() =>
            RunAsync("""{ "type": "cursor", "param": "$.after", "from": "$.next" }""", "{}", cursor, """{ "items": [1] }"""))).Message);

    [Theory]
    [InlineData("""{ "type": "page", "param": "$.page" }""", null, "pagination.param '$.page' is a place in request.body, which the recipe does not have")]
    [InlineData("""{ "type": "page", "param": "$.page" }""", """{ "page": 1 }""", "pagination.param '$.page' is also set in request.body")]
    [InlineData("""{ "type": "page", "param": "$.a.page" }""", """{ "a": [1] }""", "pagination.param '$.a.page' goes through a value of request.body that is not an object")]
    [InlineData("""{ "type": "page", "param": "$.page" }""", "[1]", "pagination.param '$.page' goes through a value of request.body that is not an object")]
    [InlineData("""{ "type": "page", "param": "$.my page" }""", "{}", "pagination.param is not a supported path")]
    [InlineData("""{ "type": "page", "param": "p", "size": 5, "sizeParam": "$.limit" }""", """{ "limit": 5 }""", "pagination.sizeParam '$.limit' is also set in request.body")]
    [InlineData("""{ "type": "page", "param": "$.page", "size": 5, "sizeParam": "$.page.size" }""", "{}", "pagination.sizeParam is the same place in request.body as param")]
    [InlineData("""{ "type": "changeTime", "param": "$.page", "fromLastRecord": "at", "size": 5 }""", Filter, "pagination.param does not apply to type changeTime")]
    public void A_place_the_body_cannot_hold_is_refused_with_the_reason(string pagination, string? body, string message)
    {
        var result = HttpRecipe.Parse(Recipe(pagination, body));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors, error => error.Code == HttpErrorCodes.PaginationInvalid);
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void The_recipes_the_documentation_shows_are_recipes()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "SyncLane.slnx")))
            directory = directory.Parent;

        var page = File.ReadAllText(Path.Combine(directory.FullName, "docs", "recipes.md")).ReplaceLineEndings("\n");
        var section = page.Split("\n### Paging in the body\n")[1].Split("\n## ")[0];
        var recipes = section.Split("```jsonc\n")[1..].Select(block => HttpRecipe.Parse(block.Split("```")[0])).ToList();

        Assert.Equal(2, recipes.Count);
        Assert.All(recipes, recipe => Assert.True(recipe.Succeeded, string.Join(" ", recipe.Errors)));
    }

    /// <summary>Only a path in the body starts with "$."; some APIs have query parameters that start with a dollar sign.</summary>
    [Fact]
    public async Task A_query_parameter_may_start_with_a_dollar_sign()
    {
        var sent = await RunAsync("""{ "type": "offset", "param": "$skip", "size": 2, "sizeParam": "$top" }""", "{}", "4", """{ "items": [1] }""");

        Assert.Equal(("https://api.example.com/items?%24skip=4&%24top=2", "{}"), (sent.Url, sent.Body));
    }

    private static void AssertJson(string expected, string actual) =>
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(expected).RootElement, JsonDocument.Parse(actual).RootElement), $"{expected}\nis not\n{actual}");

    private static string Recipe(string pagination, string? body) =>
        $$"""
        {
          "name": "test/items",
          "request": { "method": "POST", "url": "https://api.example.com/items"{{(body is null ? "" : $", \"body\": {body}")}} },
          "records": "$.items",
          "pagination": {{pagination}}
        }
        """;

    private static async Task<(JobPage Page, string Url, string Body)> RunAsync(string pagination, string body, string? cursor, string answer)
    {
        (string Url, string Body) sent = ("", "");
        var api = new FakeApi(async (request, cancellationToken) =>
        {
            sent = (request.RequestUri!.AbsoluteUri, await request.Content!.ReadAsStringAsync(cancellationToken));
            return FakeApi.Response(System.Net.HttpStatusCode.OK, answer);
        });

        var services = new ServiceCollection();
        services.AddSyncLaneHttp(http => http.Recipe("items", Recipe(pagination, body)).WriteTo((_, _) => Task.CompletedTask));
        services.AddHttpClient(HttpSource.ClientName).ConfigurePrimaryHttpMessageHandler(() => api);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var start = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var page = await scope.ServiceProvider.GetRequiredService<HttpRecipeHandler>().RunPageAsync(new Job
        {
            Id = 1, Queue = "shops", Owner = "shop-7", Lane = "shop-7", Type = "items", Mode = JobMode.Recurring,
            Status = JobStatus.Running, Cursor = cursor, AttemptCount = 1, WindowStart = start, WindowEnd = start.AddDays(1)
        }, CancellationToken.None);

        return (page, sent.Url, sent.Body);
    }
}
