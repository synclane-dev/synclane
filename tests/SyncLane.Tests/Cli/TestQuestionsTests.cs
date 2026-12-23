using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using SyncLane.Cli;
using SyncLane.Cli.Commands;
using SyncLane.Cli.Probe;
using SyncLane.Tests.Support;

namespace SyncLane.Tests.Cli;

/// <summary>
/// What <c>synclane test</c> asks an API besides two pages, against one that filters, sorts and pages its orders as the
/// test says: whether it keeps to the window, by which date, and whether its pages are as long as the recipe says.
/// </summary>
public sealed class TestQuestionsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("synclane-ask-");
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();

    public void Dispose()
    {
        _folder.Delete(recursive: true);
        _out.Dispose();
        _error.Dispose();
    }

    [Fact]
    public async Task An_API_that_keeps_to_both_ends_by_change_needs_nothing_more()
    {
        var exit = await TestAsync(new OrdersApi(), """, "until": "{{window.end}}" """);

        Assert.Equal(0, exit);
        Assert.Contains("Window:  the API goes by $.updated_at, and keeps to an earlier end too.", _out.ToString());
        Assert.Contains("Version: $.updated_at.", _out.ToString());
        Assert.EndsWith("The recipe works.", _out.ToString().TrimEnd());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_window_that_goes_by_creation_is_said_to_miss_later_changes(bool newestFirst)
    {
        await TestAsync(new OrdersApi { Filter = order => order.Created, NewestFirst = newestFirst }, """, "until": "{{window.end}}" """);

        Assert.Contains("Window:  the API goes by $.created_at, and keeps to an earlier end too.", _out.ToString());
        Assert.Contains("The window goes by $.created_at, not by $.updated_at: a record that changes after its window was read never comes again.", _out.ToString());
        Assert.DoesNotContain("The recipe works.", _out.ToString());
    }

    [Fact]
    public async Task Records_that_never_changed_leave_it_open_which_date_the_window_goes_by()
    {
        await TestAsync(new OrdersApi { Changes = false }, """, "until": "{{window.end}}" """);

        Assert.Contains("Nothing in these records tells whether the window goes by $.updated_at or by $.created_at.", _out.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_the_API_ignores_is_found(bool newestFirst)
    {
        await TestAsync(new OrdersApi { ReadsStart = false, NewestFirst = newestFirst }, """, "until": "{{window.end}}" """);

        Assert.Contains("Window:  the API did not keep to its start.", _out.ToString());
        Assert.Contains("With a later {{window.start}}, records from before it came all the same.", _out.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_end_the_API_ignores_is_found(bool newestFirst)
    {
        await TestAsync(new OrdersApi { NewestFirst = newestFirst }, """, "to": "{{window.end}}" """);

        Assert.Contains("Window:  the API goes by $.updated_at.", _out.ToString());
        Assert.Contains("With an earlier {{window.end}}, records from after it came all the same.", _out.ToString());
    }

    [Fact]
    public async Task A_recipe_without_an_end_is_told_what_that_costs()
    {
        await TestAsync(new OrdersApi(), "");

        Assert.Contains("The recipe sends no end, so every slice of history reads on to the present, and a record that changes meanwhile can hide another for good.", _out.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_window_of_days_asks_whether_the_API_takes_a_time(bool takesTime)
    {
        await TestAsync(new OrdersApi { TakesTime = takesTime }, """, "until": "{{window.end}}" """, """, "window": { "format": "date" } """);

        Assert.Contains("Window:  the API goes by $.updated_at", _out.ToString());
        Assert.Equal(takesTime, _out.ToString().Contains("The API kept to a time as well when it was tried", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_page_shorter_than_the_recipe_says_fails_the_test_when_the_list_goes_on()
    {
        var exit = await TestAsync(new OrdersApi { Most = 4 }, "");

        Assert.Equal(1, exit);
        Assert.Contains($"{CliErrorCodes.PageCutShort}: Recipe 'example-shop/orders' says a page holds 10 records and the API gave 4", _error.ToString());
        Assert.DoesNotContain("The recipe works.", _out.ToString());
    }

    [Fact]
    public async Task A_short_page_that_ends_the_list_is_the_last_one()
    {
        var exit = await TestAsync(new OrdersApi { Orders = 6 }, """, "until": "{{window.end}}" """);

        Assert.Equal((0, ""), (exit, _error.ToString()));
        Assert.Contains("The recipe works.", _out.ToString());
    }

    [Fact]
    public async Task An_empty_window_is_not_called_a_working_recipe()
    {
        var exit = await TestAsync(new OrdersApi { Orders = 0 }, "");

        Assert.Equal(0, exit);
        Assert.Contains("The API answered, but without a record nothing else could be checked.", _out.ToString());
        Assert.DoesNotContain("The recipe works.", _out.ToString());
    }

    [Fact]
    public async Task An_API_that_refuses_the_extra_question_does_not_fail_the_recipe()
    {
        var exit = await TestAsync(new OrdersApi { RefusesFrom = 3 }, """, "until": "{{window.end}}" """);

        Assert.Equal(0, exit);
        Assert.Contains("Window:  not checked: the API refused a narrower one.", _out.ToString());
    }

    /// <summary>A provider that replaces the refresh token takes an old one for a stolen one, and may end the connection.</summary>
    [Fact]
    public async Task The_extra_questions_never_send_a_refresh_token_that_was_replaced()
    {
        var api = new OrdersApi { RefreshToken = Made("refresh") };
        var environment = new Dictionary<string, string>
        {
            ["SYNCLANE_SHOP_CLIENT_ID"] = "client", ["SYNCLANE_SHOP_CLIENT_SECRET"] = Made("secret"), ["SYNCLANE_SHOP_REFRESH_TOKEN"] = api.RefreshToken
        };

        var exit = await TestAsync(api, """, "until": "{{window.end}}" """, """
            , "window": { "format": "date" },
              "auth": { "type": "oauth2", "grant": "refreshToken", "tokenUrl": "https://api.example-shop.com/token", "credential": "shop" }
            """, environment.GetValueOrDefault);

        Assert.Equal((0, ""), (exit, _error.ToString()));
        Assert.Contains("The API kept to a time as well when it was tried", _out.ToString());
        Assert.Equal((2, 0), (api.TokensGiven, api.OldTokensSent));
    }

    [Fact]
    public async Task No_more_than_six_requests_are_added_and_no_value_is_printed()
    {
        var api = new OrdersApi { ReadsStart = false };

        await TestAsync(api, """, "until": "{{window.end}}" """, """, "window": { "format": "date" } """);

        Assert.InRange(api.Asked, 3, 8);
        Assert.DoesNotContain("2026-10-30T", _out.ToString());
    }

    [Theory]
    [InlineData("https://a.test/x?updated_after=2026-10-01&page=2", "page", 2)]
    [InlineData("https://a.test/x?page_number=3", "page_number", 3)]
    [InlineData("https://a.test/x?after=Y3Vyc29y&page=2", null, 0)]
    [InlineData("https://a.test/x?page=Y3Vyc29y", null, 0)]
    [InlineData("https://a.test/x?page_after=7&page=2", null, 0)]
    [InlineData("not an address", null, 0)]
    [InlineData(null, null, 0)]
    public void A_page_number_in_the_next_address_is_told_from_a_cursor(string? address, string? param, int page)
    {
        Assert.Equal(param is null ? null : (param, page), NextLink.Numbered(address));
    }

    [Fact]
    public void A_number_is_a_date_only_when_its_name_says_so_and_a_missing_one_makes_no_field()
    {
        using var records = JsonDocument.Parse("""
            [
              { "id": 1793000000, "updated": 1793000000000, "closed_at": null, "due": "2026-11-01", "meta": { "created_at": "2026-10-01T00:00:00Z" } },
              { "id": 1793000001, "updated": 1793000001000, "closed_at": "2026-10-02T00:00:00Z", "due": "2026-11-02", "meta": { "created_at": "2026-10-02T00:00:00Z" } }
            ]
            """);

        var fields = DateField.In(records.RootElement);

        Assert.Equal(["$.updated", "$.due", "$.meta.created_at"], fields.Select(field => field.Path));
        Assert.Equal([true, false, true], fields.Select(field => field.IsExact));
    }

    /// <summary>An answer with nothing past the bound looks the same from an API that ignored it, when there was nothing there to begin with.</summary>
    [Fact]
    public void A_bound_no_record_lay_beyond_proves_nothing()
    {
        var field = new DateField("$.updated_at", [Now, Now.AddHours(1)], TimeSpan.FromSeconds(1));
        var page = new PageSeen(2, ["1", "2"], null, [], [], [field]);

        Assert.Null(WindowReading.KeptStart(field, page, Now.AddHours(-1)));
        Assert.Null(WindowReading.KeptEnd(field, page, Now.AddHours(2)));
        Assert.False(WindowReading.KeptStart(field, page, Now.AddMinutes(30)));
        Assert.False(WindowReading.KeptEnd(field, page, Now.AddMinutes(30)));
        Assert.Null(WindowReading.Middle(field with { Slack = TimeSpan.FromDays(1) }));
    }

    private Task<int> TestAsync(OrdersApi api, string end, string more = "", Func<string, string?>? environment = null)
    {
        File.WriteAllText(Path.Join(_folder.FullName, "orders.jsonc"), $$$"""
            {
              "name": "example-shop/orders",
              "request": { "url": "https://api.example-shop.com/v1/orders", "query": { "since": "{{window.start}}"{{{end}}} } },
              "records": "$.data",
              "pagination": { "type": "page", "param": "page", "size": 10, "sizeParam": "per_page" }{{{more}}}
            }
            """);

        return SynclaneCommand.RunAsync(["test", "orders.jsonc"], new CliHost
        {
            Out = _out, Error = _error, Directory = _folder.FullName, Network = () => api, Time = new ManualClock(Now), Environment = environment ?? (_ => null)
        }, CancellationToken.None);
    }

    /// <summary>A value to stand for a secret, made while the test runs.</summary>
    private static string Made(string name) => $"{name}-{Guid.NewGuid():N}";

    private sealed record Order(int Id, DateTimeOffset Created, DateTimeOffset Updated);

    /// <summary>Forty orders of the last five days, three hours apart, every other one changed a day after it was made.</summary>
    private sealed class OrdersApi : HttpMessageHandler
    {
        public Func<Order, DateTimeOffset> Filter { get; init; } = order => order.Updated;

        public int Orders { get; init; } = 40;

        public bool Changes { get; init; } = true;

        public bool NewestFirst { get; init; }

        public bool ReadsStart { get; init; } = true;

        public bool TakesTime { get; init; } = true;

        public int Most { get; init; } = 100;

        public int RefusesFrom { get; init; } = int.MaxValue;

        public int Asked { get; private set; }

        /// <summary>The one refresh token the token endpoint takes now, or <c>null</c> for an open API.</summary>
        public string? RefreshToken { get; set; }

        public int TokensGiven { get; private set; }

        public int OldTokensSent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri!.AbsolutePath == "/token" ? Token(await request.Content!.ReadAsStringAsync(cancellationToken)) : await ListAsync(request);

        private HttpResponseMessage Token(string form)
        {
            if (!form.Contains(Uri.EscapeDataString(RefreshToken!), StringComparison.Ordinal))
            {
                OldTokensSent++;
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            RefreshToken = Made($"refresh{++TokensGiven}");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{ "access_token": "{{Made("access")}}", "expires_in": 3600, "refresh_token": "{{RefreshToken}}" }""", Encoding.UTF8, "application/json")
            };
        }

        private Task<HttpResponseMessage> ListAsync(HttpRequestMessage request)
        {
            if (++Asked >= RefusesFrom)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));

            var query = request.RequestUri!.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=')).ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));
            if (!TakesTime && query["since"].Contains('T', StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));

            var start = ReadsStart ? Moment(query["since"]) : DateTimeOffset.MinValue;
            var end = query.TryGetValue("until", out var until) ? Moment(until) + (until.Contains('T', StringComparison.Ordinal) ? TimeSpan.Zero : TimeSpan.FromDays(1)) : DateTimeOffset.MaxValue;
            var size = Math.Min(Most, int.Parse(query["per_page"], CultureInfo.InvariantCulture));
            var listed = Enumerable.Range(1, Orders)
                .Select(id => (Id: id, Created: Now - TimeSpan.FromHours(3 * (Orders + 1 - id))))
                .Select(order => new Order(order.Id, order.Created, Changes && order.Id % 2 == 0 ? Min(order.Created + TimeSpan.FromDays(1), Now) : order.Created))
                .Where(order => Filter(order) >= start && Filter(order) <= end);
            var page = (NewestFirst ? listed.OrderByDescending(Filter) : listed.OrderBy(Filter))
                .Skip((int.Parse(query["page"], CultureInfo.InvariantCulture) - 1) * size).Take(size);

            var records = string.Join(", ", page.Select(order => $$"""{ "id": {{order.Id}}, "created_at": "{{order.Created:yyyy-MM-ddTHH:mm:ssZ}}", "updated_at": "{{order.Updated:yyyy-MM-ddTHH:mm:ssZ}}" }"""));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{ "data": [{{records}}] }""", Encoding.UTF8, "application/json") });
        }

        private static DateTimeOffset Min(DateTimeOffset one, DateTimeOffset other) => one < other ? one : other;

        private static DateTimeOffset Moment(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }
}
