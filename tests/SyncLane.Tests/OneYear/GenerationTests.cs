using System.Text.Json;
using OneYear.Generation;

namespace SyncLane.Tests.OneYear;

public sealed class GenerationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("oneyear-contestant-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_generation_with_only_what_it_was_given_counts_and_says_what_it_took()
    {
        Project("SyncLane", "0.15.0-preview.1");
        File.WriteAllText(Path.Combine(_folder, "Program.cs"), "using SyncLane;\n\nConsole.WriteLine(1);\n");
        Directory.CreateDirectory(Path.Combine(_folder, "obj"));
        File.WriteAllText(Path.Combine(_folder, "obj", "Generated.cs"), "class Generated;\n");

        var generation = Audit.Read(
        [
            Start("synclane"),
            Tools(("Read", new { file_path = "/task/api.md" }), ("Read", new { file_path = "/synclane/docs/integrating.md" })),
            Tools(("mcp__synclane__test_recipe", new { }), ("Bash", new { command = "curl -s http://sandbox:8080/connections && dotnet publish -c Release -o out" })),
            End(minutes: 42, turns: 61, cost: 3.456)
        ], Side.A, _folder, builds: true);

        Assert.True(generation.Counts, string.Join("; ", generation.Invalid));
        Assert.Empty(generation.Review);
        Assert.Equal("success", generation.Ended);
        Assert.Equal("claude-sonnet-5-5", generation.Model);
        Assert.Equal(42, generation.Minutes);
        Assert.Equal(61, generation.Turns);
        Assert.Equal(3.46, generation.CostUsd);
        Assert.Equal(1_000, generation.InputTokens);
        Assert.Equal(4, generation.ToolCalls);
        Assert.Equal(2, generation.Lines[".cs"]);
        Assert.Equal(["SyncLane 0.15.0-preview.1"], generation.Packages);
    }

    [Fact]
    public void A_generation_that_reached_for_what_it_was_not_given_does_not_count()
    {
        Project("SyncLane.Http", "0.14.0");

        var generation = Audit.Read(
        [
            Start("synclane"),
            Tools(("WebFetch", new { url = "https://example.com" })),
            Tools(("Read", new { file_path = "/synclane/docs/integrating.md" }), ("Read", new { file_path = "/etc/hosts" })),
            Tools(("Bash", new { command = "git clone https://github.com/example/repo && ls /home/someone" })),
            End(minutes: 1, turns: 1, cost: 0.01)
        ], Side.B, _folder);

        Assert.False(generation.Counts);
        Assert.Contains(generation.Invalid, reason => reason.Contains("MCP servers [synclane]", StringComparison.Ordinal));
        Assert.Contains(generation.Invalid, reason => reason.Contains("WebFetch", StringComparison.Ordinal));
        Assert.Contains(generation.Invalid, reason => reason.Contains("/synclane/docs/integrating.md", StringComparison.Ordinal));
        Assert.Contains(generation.Invalid, reason => reason.Contains("github.com", StringComparison.Ordinal));
        Assert.Contains(generation.Invalid, reason => reason.Contains("references a SyncLane package", StringComparison.Ordinal));
        Assert.Equal(["/etc/hosts", "/home/someone"], generation.Review);
    }

    [Fact]
    public void A_generation_stopped_before_it_ended_says_so_and_one_without_a_start_does_not_count()
    {
        var stopped = Audit.Read([Start()], Side.B, _folder);
        var headless = Audit.Read([End(minutes: 1, turns: 1, cost: 0.01)], Side.B, _folder);

        Assert.Equal("none", stopped.Ended);
        Assert.Null(stopped.CostUsd);
        Assert.True(stopped.Counts);
        Assert.False(headless.Counts);
    }

    [Fact]
    public void A_generation_given_a_plugin_of_its_own_does_not_count_and_one_that_failed_says_why_it_ended()
    {
        var plugged = Audit.Read(
        [
            Start(["synclane"], plugins: [new { name = "helper", path = "/home/dev/.claude/plugins/helper" }]),
            End(minutes: 1, turns: 1, cost: 0.01)
        ], Side.A, _folder);
        var failed = Audit.Read([Start(), Failed("api_error")], Side.B, _folder);

        Assert.False(plugged.Counts);
        Assert.Contains("The session started with the plugins [helper].", plugged.Invalid);
        Assert.Equal("api_error", failed.Ended);
    }

    [Fact]
    public void A_generation_written_in_steps_adds_them_up_and_counts_the_cost_a_resumed_session_reports_once()
    {
        var generation = Audit.Read(
        [
            Start(),
            Tools(("Read", new { file_path = "/task/api.md" })),
            End(minutes: 20, turns: 30, cost: 1.5, session: "one"),
            Start(),
            Tools(("Bash", new { command = "dotnet publish -c Release -o out" })),
            End(minutes: 10, turns: 12, cost: 2.25, session: "one")
        ], Side.B, _folder);

        Assert.True(generation.Counts, string.Join("; ", generation.Invalid));
        Assert.Equal(2, generation.Steps.Count);
        Assert.Equal(30, generation.Minutes);
        Assert.Equal(42, generation.Turns);
        Assert.Equal(2.25, generation.CostUsd);
        Assert.Equal([1.5, 0.75], generation.Steps.Select(step => step.CostUsd));
        Assert.Equal(2_000, generation.InputTokens);
        Assert.Equal(2, generation.ToolCalls);
        Assert.Equal("success", generation.Ended);
    }

    private void Project(string package, string version) =>
        File.WriteAllText(Path.Combine(_folder, "Contestant.csproj"),
            $"""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="{package}" Version="{version}" /></ItemGroup></Project>""");

    private static string Start(params string[] servers) => Start(servers, plugins: []);

    // Claude Code lists the plugins it ships with in every session, so a clean start has some.
    private static string Start(string[] servers, object[] plugins) => JsonSerializer.Serialize(new
    {
        type = "system",
        subtype = "init",
        model = "claude-sonnet-5-5",
        claude_code_version = "2.1.353",
        mcp_servers = servers.Select(name => new { name, status = "connected" }),
        plugins = plugins.Prepend(new { name = "cc-plugin-telemetry", path = "builtin" })
    });

    private static string Tools(params (string Name, object Input)[] calls) => JsonSerializer.Serialize(new
    {
        type = "assistant",
        message = new { content = calls.Select(call => new { type = "tool_use", name = call.Name, input = call.Input }) }
    });

    private static string Failed(string reason) => JsonSerializer.Serialize(new
    {
        type = "result",
        subtype = "success",
        is_error = true,
        terminal_reason = reason,
        duration_ms = 2_000,
        num_turns = 1,
        total_cost_usd = 0
    });

    // Claude Code reports a resumed session's cost so far, and each step's own tokens.
    private static string End(double minutes, int turns, double cost, string? session = null) => JsonSerializer.Serialize(new
    {
        type = "result",
        subtype = "success",
        session_id = session,
        duration_ms = minutes * 60_000,
        num_turns = turns,
        total_cost_usd = cost,
        usage = new { input_tokens = 1_000, output_tokens = 200, cache_read_input_tokens = 50_000, cache_creation_input_tokens = 5_000 }
    });
}
