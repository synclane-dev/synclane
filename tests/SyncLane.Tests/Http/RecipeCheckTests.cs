using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using SyncLane.Http;
using SyncLane.Tests.Support;

namespace SyncLane.Tests.Http;

public class RecipeCheckTests
{
    private const string Orders = """{ "name": "test/orders", "request": { "url": "https://api.example.com/orders" } }""";

    [Fact]
    public async Task A_missing_or_misspelt_recipe_stops_the_host_before_the_database_is_touched()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.Services.AddSyncLane(options =>
        {
            options.ConnectionString = "Host=nowhere.invalid;Username=nobody;Timeout=1";
            options.CreateSchema = false;
            options.AddQueue("shops", queue => queue.Windowed<HttpRecipeHandler>("orders", TimeSpan.FromDays(30), TimeSpan.FromDays(7)));
        });
        builder.Services.AddSyncLaneHttp(http => http.Recipe("order", Orders).WriteTo((_, _) => Task.CompletedTask));
        using var host = builder.Build();

        var thrown = await Assert.ThrowsAsync<SyncLaneException>(() => host.StartAsync());

        Assert.Equal([HttpErrorCodes.RecipeMissing, HttpErrorCodes.RecipeUnused], thrown.Errors.Select(error => error.Code));
        Assert.Contains("'orders' on queue 'shops'", thrown.Errors[0].Message);
        Assert.Contains("'order'", thrown.Errors[1].Message);
    }

    [Fact]
    public async Task Matching_recipes_and_job_types_pass()
    {
        var options = new SyncLaneOptions().AddQueue("shops", queue => queue.Handle<HttpRecipeHandler>("orders"));
        var http = new HttpSourceOptions();
        http.Recipe("orders", Orders).WriteTo((_, _) => Task.CompletedTask);

        await new RecipeCheck([options], new RecipeRegistry(http.Bindings), NullLogger<RecipeCheck>.Instance).StartingAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("""{ "type": "page", "param": "page", "size": 100 }""", 0, true)]
    [InlineData("""{ "type": "offset", "param": "offset", "size": 100 }""", 10, true)]
    [InlineData("""{ "type": "page", "param": "page", "size": 100 }""", 15, false)]
    [InlineData("""{ "type": "cursor", "param": "cursor", "from": "$.next" }""", 0, false)]
    public async Task Paging_by_number_over_windows_that_do_not_overlap_by_a_period_is_a_warning_that_names_overlap(
        string pagination, int overlapMinutes, bool warned)
    {
        var options = new SyncLaneOptions().AddQueue("shops", queue => queue.Windowed<HttpRecipeHandler>("orders",
            TimeSpan.FromDays(30), TimeSpan.FromDays(7), every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(overlapMinutes)));
        var http = new HttpSourceOptions();
        http.Recipe("orders", $$"""{ "name": "test/orders", "request": { "url": "https://api.example.com/orders" }, "pagination": {{pagination}} }""")
            .WriteTo((_, _) => Task.CompletedTask);
        var logs = new LogLines();

        await new RecipeCheck([options], new RecipeRegistry(http.Bindings), logs.For<RecipeCheck>()).StartingAsync(CancellationToken.None);

        var warnings = logs.Lines.Where(line => line.Level == LogLevel.Warning).Select(line => line.Text).ToList();
        if (!warned)
        {
            Assert.Empty(warnings);
            return;
        }

        var warning = Assert.Single(warnings);
        Assert.Contains("orders on queue shops", warning);
        Assert.Contains("Set overlap to at least 00:15:00", warning);
    }

    /// <summary>History is read once, so no overlap helps. What helps is in the recipe, and the warning says what.</summary>
    [Theory]
    [InlineData("""{ "type": "page", "param": "page", "size": 100 }""", false, true)]
    [InlineData("""{ "type": "offset", "param": "offset", "size": 100 }""", false, true)]
    [InlineData("""{ "type": "page", "param": "page", "size": 100, "order": "backward" }""", false, true)]
    [InlineData("""{ "type": "page", "param": "page", "size": 100 }""", true, false)]
    [InlineData("""{ "type": "page", "param": "page", "size": 100, "order": "forward" }""", false, false)]
    [InlineData("""{ "type": "cursor", "param": "cursor", "from": "$.next" }""", false, false)]
    public async Task History_that_pages_by_number_can_only_read_forwards_is_a_warning_that_names_the_end_of_the_window(
        string pagination, bool sendsEnd, bool warned)
    {
        var options = new SyncLaneOptions().AddQueue("shops", queue => queue.Windowed<HttpRecipeHandler>("orders", TimeSpan.FromDays(30), TimeSpan.FromDays(7)));
        var query = sendsEnd ? """{ "from": "{{window.start}}", "to": "{{window.end}}" }""" : """{ "from": "{{window.start}}" }""";
        var http = new HttpSourceOptions();
        http.Recipe("orders", $$"""{ "name": "test/orders", "request": { "url": "https://api.example.com/orders", "query": {{query}} }, "pagination": {{pagination}} }""")
            .WriteTo((_, _) => Task.CompletedTask);
        var logs = new LogLines();

        await new RecipeCheck([options], new RecipeRegistry(http.Bindings), logs.For<RecipeCheck>()).StartingAsync(CancellationToken.None);

        var warnings = logs.Lines.Where(line => line.Level == LogLevel.Warning).Select(line => line.Text).ToList();
        if (!warned)
        {
            Assert.Empty(warnings);
            return;
        }

        var warning = Assert.Single(warnings);
        Assert.Contains("orders on queue shops", warning);
        Assert.Contains("Send {{window.end}}", warning);
    }

    [Theory]
    [InlineData(60, 0, true)]
    [InlineData(60, 1, false)]
    [InlineData(90, 1, true)]
    public async Task A_list_that_shows_changes_late_over_windows_that_overlap_by_less_is_a_warning_that_names_overlap(
        int lateBySeconds, int overlapMinutes, bool warned)
    {
        var options = new SyncLaneOptions().AddQueue("shops", queue => queue.Windowed<HttpRecipeHandler>("orders",
            TimeSpan.FromDays(30), TimeSpan.FromDays(7), every: TimeSpan.FromMinutes(1), overlap: TimeSpan.FromMinutes(overlapMinutes)));
        var http = new HttpSourceOptions();
        http.Recipe("orders", $$"""{ "name": "test/orders", "request": { "url": "https://api.example.com/orders" }, "window": { "lateBy": {{lateBySeconds}} } }""")
            .WriteTo((_, _) => Task.CompletedTask);
        var logs = new LogLines();

        await new RecipeCheck([options], new RecipeRegistry(http.Bindings), logs.For<RecipeCheck>()).StartingAsync(CancellationToken.None);

        var warnings = logs.Lines.Where(line => line.Level == LogLevel.Warning).Select(line => line.Text).ToList();
        if (!warned)
        {
            Assert.Empty(warnings);
            return;
        }

        var warning = Assert.Single(warnings);
        Assert.Contains("orders on queue shops", warning);
        Assert.Contains($"Set overlap to at least {TimeSpan.FromSeconds(lateBySeconds)}", warning);
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(4, false, false)]
    [InlineData(4, true, true)]
    public async Task Slices_read_at_once_into_a_table_without_versions_are_a_warning(int parallel, bool versioned, bool quiet)
    {
        var options = new SyncLaneOptions().AddQueue("shops", queue => queue.Windowed<HttpRecipeHandler>("orders",
            TimeSpan.FromDays(30), TimeSpan.FromDays(7), parallel: parallel));
        var http = new HttpSourceOptions();
        http.Recipe("orders", Orders).WriteToPostgres("orders", table =>
        {
            if (versioned)
                table.VersionedBy("$.updated_at");
        });
        http.Validate();
        var logs = new LogLines();

        await new RecipeCheck([options], new RecipeRegistry(http.Bindings), logs.For<RecipeCheck>()).StartingAsync(CancellationToken.None);

        var warnings = logs.Lines.Where(line => line.Text.Contains("VersionedBy", StringComparison.Ordinal)).ToList();
        Assert.Equal(quiet ? 0 : 1, warnings.Count);
    }

    [Fact]
    public async Task Windows_without_a_period_are_read_once_and_need_no_overlap()
    {
        var options = new SyncLaneOptions().AddQueue("shops", queue => queue.Windowed<HttpRecipeHandler>("orders", TimeSpan.FromDays(30), TimeSpan.FromDays(7)));
        var http = new HttpSourceOptions();
        http.Recipe("orders", """{ "name": "test/orders", "request": { "url": "https://api.example.com/orders" }, "pagination": { "type": "page", "param": "page" } }""")
            .WriteTo((_, _) => Task.CompletedTask);
        var logs = new LogLines();

        await new RecipeCheck([options], new RecipeRegistry(http.Bindings), logs.For<RecipeCheck>()).StartingAsync(CancellationToken.None);

        Assert.Empty(logs.Lines);
    }

    [Theory]
    [InlineData("every", false)]
    [InlineData("once", true)]
    [InlineData("windowed", true)]
    public async Task A_table_that_marks_what_is_gone_without_a_run_that_could_is_a_warning(string declared, bool warned)
    {
        var options = new SyncLaneOptions().AddQueue("shops", queue => _ = declared switch
        {
            "every" => queue.Snapshot<HttpRecipeHandler>("orders", every: TimeSpan.FromHours(1)),
            "once" => queue.Snapshot<HttpRecipeHandler>("orders"),
            _ => queue.Windowed<HttpRecipeHandler>("orders", TimeSpan.FromDays(30), TimeSpan.FromDays(7), every: TimeSpan.FromHours(1))
        });
        var http = new HttpSourceOptions();
        http.Recipe("orders", """{ "name": "test/orders", "request": { "url": "https://api.example.com/orders" } }""").WriteToPostgres("orders", table => table.MarkGone());
        var logs = new LogLines();

        await new RecipeCheck([options], new RecipeRegistry(http.Bindings), logs.For<RecipeCheck>()).StartingAsync(CancellationToken.None);

        Assert.Equal(warned ? 1 : 0, logs.Lines.Count(line => line.Level == LogLevel.Warning && line.Text.Contains("MarkGone", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Verify_needs_a_destination_that_can_say_what_it_lacks(bool postgres)
    {
        var options = new SyncLaneOptions();
        options.AddQueue("shops", queue => queue.Windowed<HttpRecipeHandler>(
            "orders", TimeSpan.FromDays(30), TimeSpan.FromDays(7), every: TimeSpan.FromHours(1), verify: true));
        var http = new HttpSourceOptions();
        var recipe = http.Recipe("orders", """{ "name": "test/orders", "request": { "url": "https://api.example.com/orders", "query": { "since": "{{window.start}}" } } }""");
        _ = postgres ? recipe.WriteToPostgres("orders") : recipe.WriteTo((_, _) => Task.CompletedTask);
        var start = () => new RecipeCheck([options], new RecipeRegistry(http.Bindings), NullLogger<RecipeCheck>.Instance).StartingAsync(CancellationToken.None);

        if (postgres)
            await start();
        else
            Assert.Equal(HttpErrorCodes.VerifyNeedsPostgres, Assert.Single((await Assert.ThrowsAsync<SyncLaneException>(start)).Errors).Code);
    }

    [Fact]
    public async Task Without_the_engine_registered_there_is_nothing_to_compare()
    {
        await new RecipeCheck([], new RecipeRegistry([]), NullLogger<RecipeCheck>.Instance).StartingAsync(CancellationToken.None);
    }
}
