using System.IO.Pipelines;
using System.Net;
using System.Text;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SyncLane.Cli;
using SyncLane.Cli.Mcp;
using SyncLane.Tests.Support;

namespace SyncLane.Tests.Cli;

/// <summary>
/// <c>synclane mcp</c> as an assistant sees it: over a real MCP session with a client, against a fake shop API. The
/// tools return what the commands print and nothing more: no token, wherever it came from.
/// </summary>
public sealed class McpTests : IDisposable
{
    private const string Url = "https://api.example-shop.com/v1/orders?updated_since=2026-10-01T00:00:00Z&page=1&per_page=2";
    private const string EnvironmentToken = "ENVTOKEN";

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("synclane-mcp-");
    private readonly ShopApi _api = new();

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public async Task An_assistant_sees_every_tool_with_its_description_and_whether_it_reaches_the_network()
    {
        await using var session = await Session.StartAsync(Host());

        var tools = await session.Client.ListToolsAsync();

        Assert.Equal(
            ["synclane_check", "synclane_explain_error", "synclane_init", "synclane_integration_guide", "synclane_recipe_guide", "synclane_recipe_schema", "synclane_rehearse", "synclane_test"],
            tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, tool => Assert.False(string.IsNullOrWhiteSpace(tool.Description)));
        Assert.Equal(
            ["synclane_init", "synclane_test"],
            tools.Where(tool => tool.ProtocolTool.Annotations?.OpenWorldHint == true).Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.Contains("environment variable", session.Client.ServerInstructions);
    }

    [Fact]
    public async Task A_running_application_adds_tools_that_only_read_and_the_recipe_tools_stay()
    {
        using var application = ServerConnection.Create(Host(), "https://app.example.com/synclane").Value!;
        await using var session = await Session.StartAsync(Host(), application);

        var tools = await session.Client.ListToolsAsync();
        var added = tools.Where(tool => tool.Name is "synclane_status" or "synclane_owner" or "synclane_jobs" or "synclane_activity").ToList();

        Assert.Equal(12, tools.Count);
        Assert.Equal(4, added.Count);
        Assert.All(added, tool => Assert.True(tool.ProtocolTool.Annotations is { ReadOnlyHint: true, OpenWorldHint: true }));
        Assert.Contains("These tools change nothing", session.Client.ServerInstructions);
        Assert.Contains("environment variable", session.Client.ServerInstructions);
    }

    [Theory]
    [InlineData(ServerConnection.TokenVariable)]
    [InlineData("synclane_server_bearer")]
    public async Task The_application_s_token_cannot_be_sent_to_an_address_the_conversation_gives(string variable)
    {
        // Windows reads variables whatever their case, so every spelling is tried as if the machine did.
        var host = Host().Reading(name => name.Equals(ServerConnection.TokenVariable, StringComparison.OrdinalIgnoreCase) ? EnvironmentToken : null);
        await using var session = await Session.StartAsync(host);

        var text = await CallAsync(session, "synclane_init", new() { ["curl"] = $"curl -H 'Authorization: Bearer ${variable}' '{Url}'" });

        Assert.DoesNotContain(EnvironmentToken, text);
        Assert.All(_api.Seen, request => Assert.DoesNotContain(EnvironmentToken, request.Authorization ?? ""));
    }

    /// <summary>It can hold a password, and the conversation says where a request goes.</summary>
    [Theory]
    [InlineData("SYNCLANE_REHEARSAL_DB")]
    [InlineData("synclane_rehearsal_db")]
    public async Task The_rehearsal_s_connection_string_cannot_be_sent_to_an_address_the_conversation_gives(string variable)
    {
        var host = Host().Reading(name => name.Equals("SYNCLANE_REHEARSAL_DB", StringComparison.OrdinalIgnoreCase) ? EnvironmentToken : null);
        await using var session = await Session.StartAsync(host);

        var text = await CallAsync(session, "synclane_init", new() { ["curl"] = $"curl -H 'X-Any: ${variable}' '{Url}'" });

        Assert.NotEmpty(_api.Seen);
        Assert.DoesNotContain(EnvironmentToken, text);
        Assert.All(_api.Headers, headers => Assert.DoesNotContain(EnvironmentToken, headers));
    }

    [Fact]
    public async Task A_rehearsal_without_a_database_says_which_variable_names_one()
    {
        await using var session = await Session.StartAsync(Host());
        await CallAsync(session, "synclane_init", new() { ["curl"] = $"curl '{Url}'" });

        var text = await CallAsync(session, "synclane_rehearse", new() { ["file"] = "orders.jsonc" });

        Assert.StartsWith("Failed.", text);
        Assert.Contains(CliErrorCodes.RehearsalDatabaseMissing, text);
        Assert.Contains("SYNCLANE_REHEARSAL_DB", text);
    }

    [Fact]
    public async Task Init_reads_a_token_written_as_a_variable_from_the_environment_and_never_returns_it()
    {
        await using var session = await Session.StartAsync(Host());

        var init = await CallAsync(session, "synclane_init", new() { ["curl"] = $"curl -H 'Authorization: Bearer $SHOP_TOKEN' '{Url}'" });
        var test = await CallAsync(session, "synclane_test", new() { ["file"] = "orders.jsonc" });

        Assert.Equal($"Bearer {EnvironmentToken}", _api.Seen[0].Authorization);
        Assert.StartsWith("Done.", init);
        Assert.Contains("--- orders.jsonc ---", init);
        Assert.Contains("\"name\"", init);
        Assert.StartsWith("Done.", test);
        Assert.DoesNotContain(EnvironmentToken, init);
        Assert.DoesNotContain(EnvironmentToken, test);
        Assert.DoesNotContain(EnvironmentToken, await File.ReadAllTextAsync(Path.Combine(_folder.FullName, "orders.jsonc")));
    }

    [Fact]
    public async Task Init_creates_the_folder_of_the_file_it_writes()
    {
        await using var session = await Session.StartAsync(Host());

        var init = await CallAsync(session, "synclane_init", new() { ["curl"] = $"curl '{Url}'", ["file"] = "recipes/orders.jsonc" });

        Assert.StartsWith("Done.", init);
        Assert.True(File.Exists(Path.Combine(_folder.FullName, "recipes", "orders.jsonc")));
    }

    [Fact]
    public async Task A_path_outside_the_folder_is_refused_before_anything_is_sent_or_read()
    {
        var tools = new RecipeTools(Host());
        var outside = Path.Combine(Path.GetTempPath(), "elsewhere.jsonc");
        var escaped = $"escaped-{Guid.NewGuid():N}.jsonc";

        var init = await tools.InitAsync($"curl '{Url}'", file: $"../{escaped}");
        var check = await tools.CheckAsync("../../etc/hosts");
        var test = await tools.TestAsync(outside);
        var rehearse = await tools.RehearseAsync(outside);

        Assert.All([init, check, test, rehearse], text => Assert.Contains(CliErrorCodes.PathOutsideFolder, text));
        Assert.Empty(_api.Seen);
        Assert.False(File.Exists(Path.Combine(_folder.Parent!.FullName, escaped)));
    }

    [Fact]
    public async Task Check_names_every_problem_of_a_recipe_and_says_when_it_is_valid()
    {
        var tools = new RecipeTools(Host());
        await File.WriteAllTextAsync(Path.Combine(_folder.FullName, "broken.jsonc"), """{ "name": "shop/orders" }""");
        await tools.InitAsync($"curl '{Url}'");

        var broken = await tools.CheckAsync("broken.jsonc");
        var valid = await tools.CheckAsync("orders.jsonc");

        Assert.Contains("problems", broken);
        Assert.Contains("SL5", broken);
        Assert.Contains("is a valid recipe", valid);
    }

    [Fact]
    public void The_error_catalog_and_the_schema_are_this_version_s()
    {
        var tools = new RecipeTools(Host());

        Assert.Contains("never planned", tools.ExplainError(SyncErrorCodes.OwnerTypeNotPlanned));
        Assert.Contains("Fix:", tools.ExplainError(" sl6012 "));
        Assert.Contains("not a code this version knows", tools.ExplainError("SL9999"));
        Assert.Contains("not a SyncLane error code", tools.ExplainError("drop table"));
        Assert.Contains("\"$schema\"", tools.Schema());
    }

    [Fact]
    public async Task The_integration_guide_starts_with_the_rules_the_usual_case_and_the_names_of_the_other_parts()
    {
        await using var session = await Session.StartAsync(Host());

        var first = await CallAsync(session, "synclane_integration_guide", []);
        var parts = await CallAsync(session, "synclane_integration_guide", new() { ["parts"] = new[] { "step 4b", "#d1-handler-or-recipe" } });

        Assert.StartsWith("## For an AI assistant reading this page", first);
        Assert.Contains("AddHelpdeskSync(this IServiceCollection services", first);
        Assert.Contains("- step-3-the-owner-source", first);
        Assert.DoesNotContain("### Step 3", first);
        Assert.InRange(first.Length, 1, 20_000);
        Assert.StartsWith("### Step 4b. A recipe", parts);
        Assert.Contains("### D1. Handler or recipe", parts);
        Assert.DoesNotContain("### Step 5", parts);
    }

    [Theory]
    [InlineData("step-1", "### Step 1. Add the packages")]
    [InlineData("Step 12", "### Step 12. Deploy")]
    [InlineData("step", "There is no part 'step'")]
    [InlineData("", "There is no part ''")]
    [InlineData("webhooks", "There is no part 'webhooks'")]
    public void A_part_of_the_integration_guide_is_found_by_the_start_of_its_name_when_only_one_has_it(string name, string start)
    {
        var text = new RecipeTools(Host()).IntegrationGuidance([name]);

        Assert.StartsWith(start, text);
        Assert.Equal(start.StartsWith("There", StringComparison.Ordinal), text.Contains("- step-3-the-owner-source"));
    }

    /// <summary>The parts hold the whole page, and a link on it is a name the tool knows.</summary>
    [Theory]
    [InlineData("integrating.md")]
    [InlineData("recipes.md")]
    public void The_parts_of_a_guide_are_the_page_in_docs(string file)
    {
        var guide = file == "recipes.md" ? Guide.Recipes : Guide.Integrating;
        var page = File.ReadAllText(Path.Combine(Repository(), "docs", file)).ReplaceLineEndings("\n");
        var links = System.Text.RegularExpressions.Regex.Matches(page, @"\]\(#([^)]+)\)").Select(link => link.Groups[1].Value).Distinct();
        var names = guide.Parts.Select(part => part.Name).ToList();

        Assert.Equal(page[page.IndexOf("\n## ", StringComparison.Ordinal)..].Where(character => !char.IsWhiteSpace(character)),
            string.Concat(guide.Parts.Select(part => part.Text)).Where(character => !char.IsWhiteSpace(character)));
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.All(links, link => Assert.Contains(link, names));
        Assert.All(guide.Parts, part => Assert.InRange(part.Text.Length, 1, 20_000));
    }

    [Fact]
    public async Task The_recipe_guide_starts_with_what_every_recipe_has_and_the_names_of_the_other_parts()
    {
        await using var session = await Session.StartAsync(Host());

        var first = await CallAsync(session, "synclane_recipe_guide", []);
        var parts = await CallAsync(session, "synclane_recipe_guide", new() { ["parts"] = new[] { "oauth-20" } });

        Assert.StartsWith("## A recipe", first);
        Assert.Contains("## Pagination", first);
        Assert.Contains("- oauth-20", first);
        Assert.DoesNotContain("### OAuth 2.0", first);
        Assert.InRange(first.Length, 1, 25_000);
        Assert.StartsWith("### OAuth 2.0", parts);
    }

    [Fact]
    public async Task Test_reads_a_credential_under_the_name_the_environment_has()
    {
        await using var session = await Session.StartAsync(Host().Reading(name => name == "SHOP_TOKEN" ? EnvironmentToken : null));
        await CallAsync(session, "synclane_init", new() { ["curl"] = $"curl -H 'Authorization: Bearer $SHOP_TOKEN' '{Url}'" });

        var without = await CallAsync(session, "synclane_test", new() { ["file"] = "orders.jsonc" });
        var asked = System.Text.RegularExpressions.Regex.Match(without, "SYNCLANE_[A-Z_]+").Value;
        _api.Seen.Clear();
        var with = await CallAsync(session, "synclane_test", new() { ["file"] = "orders.jsonc", ["variables"] = new Dictionary<string, string> { [asked] = "SHOP_TOKEN" } });

        Assert.Contains(CliErrorCodes.CredentialNotGiven, without);
        Assert.Contains("'variables'", without);
        Assert.StartsWith("Done.", with);
        Assert.DoesNotContain(EnvironmentToken, with);
        Assert.All(_api.Seen, request => Assert.Equal($"Bearer {EnvironmentToken}", request.Authorization));
    }

    [Theory]
    [InlineData("SYNCLANE_REHEARSAL_DB")]
    [InlineData("synclane_rehearsal_db")]
    [InlineData(ServerConnection.TokenVariable)]
    public async Task Test_does_not_read_a_protected_variable_under_another_name(string variable)
    {
        var host = Host().Reading(name => name.Equals(variable, StringComparison.OrdinalIgnoreCase) || name == "SHOP_TOKEN" ? EnvironmentToken : null);
        await using var session = await Session.StartAsync(host);
        await CallAsync(session, "synclane_init", new() { ["curl"] = $"curl -H 'Authorization: Bearer $SHOP_TOKEN' '{Url}'" });
        var asked = System.Text.RegularExpressions.Regex.Match(await CallAsync(session, "synclane_test", new() { ["file"] = "orders.jsonc" }), "SYNCLANE_[A-Z_]+").Value;
        _api.Seen.Clear();

        var text = await CallAsync(session, "synclane_test", new() { ["file"] = "orders.jsonc", ["variables"] = new Dictionary<string, string> { [asked] = variable } });

        Assert.Contains(CliErrorCodes.CredentialNotGiven, text);
        Assert.Empty(_api.Seen);
    }

    [Fact]
    public async Task A_folder_that_does_not_exist_stops_the_server_before_it_starts()
    {
        using var error = new StringWriter();
        var host = new CliHost { Out = TextWriter.Null, Error = error, Directory = _folder.FullName };

        var code = await McpCommand.RunAsync(host, "no-such-folder", null, CancellationToken.None);

        Assert.Equal(1, code);
        Assert.Contains(CliErrorCodes.FolderMissing, error.ToString());
    }

    [Fact]
    public void A_variable_that_is_not_set_is_left_as_written()
    {
        var tools = new RecipeTools(Host());

        Assert.Equal(
            $"-H 'X-Key: {EnvironmentToken}' -H 'X-Other: $UNSET' {EnvironmentToken}x",
            tools.Expand("-H 'X-Key: $SHOP_TOKEN' -H 'X-Other: $UNSET' ${SHOP_TOKEN}x"));
    }

    private static async Task<string> CallAsync(Session session, string tool, Dictionary<string, object?> arguments)
    {
        var result = await session.Client.CallToolAsync(tool, arguments);
        return string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
    }

    private CliHost Host() => new()
    {
        Out = TextWriter.Null,
        Error = TextWriter.Null,
        Directory = _folder.FullName,
        Environment = name => name is "SHOP_TOKEN" or "SYNCLANE_EXAMPLE_SHOP_TOKEN" ? EnvironmentToken : null,
        Network = () => _api,
        Time = new ManualClock(new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero))
    };

    private static string Repository()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "CLAUDE.md")))
            folder = folder.Parent;

        return folder?.FullName ?? throw new DirectoryNotFoundException(AppContext.BaseDirectory);
    }

    /// <summary>A server and a client joined by two pipes, as an assistant and <c>synclane mcp</c> are by stdio.</summary>
    private sealed class Session : IAsyncDisposable
    {
        private readonly McpServer _server;
        private readonly Task _running;
        private readonly CancellationTokenSource _stop = new();

        private Session(McpServer server, McpClient client)
        {
            _server = server;
            Client = client;
            _running = server.RunAsync(_stop.Token);
        }

        public McpClient Client { get; private set; }

        public static async Task<Session> StartAsync(CliHost host, ServerConnection? application = null)
        {
            var toServer = new Pipe();
            var toClient = new Pipe();
            var options = McpCommand.Options(host, application);
            var server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), options);
            var session = new Session(server, null!);
            session.Client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()));
            return session;
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _stop.CancelAsync();
            await _running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _server.DisposeAsync();
            _stop.Dispose();
        }
    }

    /// <summary>Two pages of two orders each, then nothing.</summary>
    private sealed class ShopApi : HttpMessageHandler
    {
        public List<(string? Page, string? Authorization)> Seen { get; } = [];

        public List<string> Headers { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var page = request.RequestUri!.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=')).FirstOrDefault(pair => pair[0] == "page")?[1];
            lock (Seen)
            {
                Seen.Add((page, request.Headers.Authorization?.ToString()));
                Headers.Add(request.Headers.ToString());
            }

            var number = int.Parse(page ?? "1", System.Globalization.CultureInfo.InvariantCulture);
            var ids = number switch { 1 => new[] { 1, 2 }, 2 => [3, 4], _ => [] };
            var records = string.Join(", ", ids.Select(id => $$"""{ "id": {{id}}, "updated_at": "2026-10-30T09:00:00Z", "total": {{id * 10}} }"""));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{ "data": [{{records}}] }""", Encoding.UTF8, "application/json")
            });
        }
    }
}
