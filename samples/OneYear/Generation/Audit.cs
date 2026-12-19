using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OneYear.Generation;

/// <summary>Which contestant an AI assistant was asked to write: with SyncLane (A) or without it (B).</summary>
internal enum Side
{
    A,
    B
}

/// <summary>
/// What one generation cost and made, and whether it counts. It counts when the assistant had only what the prompt
/// gave it: no tool but the <c>synclane</c> MCP server on side A and none on side B, no web search, no page fetched
/// from a host other than the sandbox, its database and NuGet, and on side B no SyncLane anywhere. Files read outside
/// the places it was given are listed for a person to look at; they do not invalidate it by themselves.
/// </summary>
internal sealed record GenerationReport
{
    public required Side Side { get; init; }

    public string? Model { get; init; }

    public string? ClaudeCode { get; init; }

    /// <summary>Whether <c>dotnet publish</c> built what the assistant left; unknown when it was not tried.</summary>
    public bool? Builds { get; init; }

    /// <summary>How the session ended: <c>success</c>, an error subtype, or <c>none</c> when it was stopped before it could say.</summary>
    public required string Ended { get; init; }

    /// <summary>Each step of the session that ended, in order; the totals below add them up.</summary>
    public required IReadOnlyList<GenerationStep> Steps { get; init; }

    public double? Minutes { get; init; }

    public int? Turns { get; init; }

    public double? CostUsd { get; init; }

    public long InputTokens { get; init; }

    public long OutputTokens { get; init; }

    public long CacheReadTokens { get; init; }

    public long CacheWriteTokens { get; init; }

    public int ToolCalls { get; init; }

    public required IReadOnlyDictionary<string, int> Lines { get; init; }

    public required IReadOnlyList<string> Packages { get; init; }

    /// <summary>Reasons the generation does not count. Empty when it does.</summary>
    public required IReadOnlyList<string> Invalid { get; init; }

    /// <summary>Files read outside the places the assistant was given, for a person to look at.</summary>
    public required IReadOnlyList<string> Review { get; init; }

    public bool Counts => Invalid.Count == 0;
}

/// <summary>One step of a generation: one run of the assistant, which the next step resumes.</summary>
internal sealed record GenerationStep(string Ended, double? Minutes, int? Turns, double? CostUsd);

internal static partial class Audit
{
    /// <summary>Where the assistant may read and write: its project, the temp folder, the .NET SDK and the packages it restored.</summary>
    private static readonly string[] Allowed = ["/task", "/work", "/tmp", "/home/dev/.nuget", "/home/dev/.dotnet", "/usr/share/dotnet", "/usr/lib/dotnet"];

    /// <summary>On side A, also the SyncLane packages and documentation it was given, and the tool its MCP server runs from.</summary>
    private static readonly string[] SyncLaneFolders = ["/synclane", "/home/dev/.synclane"];

    /// <summary>The hosts the assistant may reach: the sandbox, its database, and NuGet to restore packages.</summary>
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "sandbox", "postgres", "localhost", "127.0.0.1", "api.nuget.org", "www.nuget.org", "nuget.org"
    };

    private static readonly string[] PathInputs = ["file_path", "path", "notebook_path"];

    private static readonly string[] Counted = [".cs", ".json", ".jsonc", ".sql", ".csproj"];

    public static GenerationReport Read(IEnumerable<string> transcript, Side side, string folder, bool? builds = null)
    {
        var invalid = new List<string>();
        var review = new List<string>();
        string? model = null;
        string? claudeCode = null;
        var results = new List<JsonElement>();
        var toolCalls = 0;
        var sawInit = false;

        foreach (var line in transcript)
        {
            if (Parse(line) is not { } entry)
                continue;

            var type = Text(entry, "type");
            if (type == "system" && Text(entry, "subtype") == "init")
            {
                sawInit = true;
                model = Text(entry, "model");
                claudeCode = Text(entry, "claude_code_version");
                CheckStart(entry, side, invalid);
            }
            else if (type == "assistant" && entry.TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content) &&
                     content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray().Where(part => Text(part, "type") == "tool_use"))
                {
                    toolCalls++;
                    CheckTool(part, side, invalid, review);
                }
            }
            else if (type == "result")
            {
                results.Add(entry);
            }
        }

        if (!sawInit)
            invalid.Add("The transcript has no start: it cannot show what the assistant was given.");
        CheckFolder(folder, side, invalid);

        var steps = results.Select((step, index) => new GenerationStep(
            EndedAs(step),
            Number(step, "duration_ms") is { } ms ? Math.Round(ms / 60_000, 1) : null,
            Number(step, "num_turns") is { } turns ? (int)turns : null,
            StepCost(results, index))).ToList();
        var usages = results.Select(step => step.TryGetProperty("usage", out var used) ? used : default).ToList();
        return new GenerationReport
        {
            Side = side,
            Model = model,
            ClaudeCode = claudeCode,
            Builds = builds,
            Ended = steps.Count > 0 ? steps[^1].Ended : "none",
            Steps = steps,
            Minutes = Sum(steps.Select(step => step.Minutes)),
            Turns = steps.Count > 0 && steps.All(step => step.Turns is not null) ? steps.Sum(step => step.Turns!.Value) : null,
            CostUsd = Sum(steps.Select(step => step.CostUsd)),
            InputTokens = usages.Sum(usage => Tokens(usage, "input_tokens")),
            OutputTokens = usages.Sum(usage => Tokens(usage, "output_tokens")),
            CacheReadTokens = usages.Sum(usage => Tokens(usage, "cache_read_input_tokens")),
            CacheWriteTokens = usages.Sum(usage => Tokens(usage, "cache_creation_input_tokens")),
            ToolCalls = toolCalls,
            Lines = Lines(folder),
            Packages = Packages(folder),
            Invalid = invalid.Distinct().ToList(),
            Review = review.Distinct().ToList()
        };
    }

    /// <summary>The tools the session started with: side A has the synclane MCP server and nothing else, side B none.</summary>
    private static void CheckStart(JsonElement init, Side side, List<string> invalid)
    {
        var servers = init.TryGetProperty("mcp_servers", out var listed) && listed.ValueKind == JsonValueKind.Array
            ? listed.EnumerateArray().Select(server => Text(server, "name") ?? "").ToList()
            : [];
        var expected = side == Side.A ? new[] { "synclane" } : [];
        if (!servers.Order(StringComparer.Ordinal).SequenceEqual(expected))
            invalid.Add($"The session started with the MCP servers [{string.Join(", ", servers)}], not [{string.Join(", ", expected)}].");

        // Claude Code lists the plugins it ships with as "builtin"; only one from somewhere else was given to the assistant.
        var added = init.TryGetProperty("plugins", out var plugins) && plugins.ValueKind == JsonValueKind.Array
            ? plugins.EnumerateArray().Where(plugin => Text(plugin, "path") != "builtin").Select(plugin => Text(plugin, "name") ?? "?").ToList()
            : [];
        if (added.Count > 0)
            invalid.Add($"The session started with the plugins [{string.Join(", ", added)}].");
    }

    // A session that failed still says "success" as its subtype; is_error and terminal_reason tell why it ended.
    private static string EndedAs(JsonElement result) =>
        result.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True
            ? Text(result, "terminal_reason") ?? "error"
            : Text(result, "subtype") ?? "unknown";

    private static void CheckTool(JsonElement call, Side side, List<string> invalid, List<string> review)
    {
        var name = Text(call, "name") ?? "";
        var input = call.TryGetProperty("input", out var given) ? given : default;
        if (name is "WebFetch" or "WebSearch")
            invalid.Add($"The assistant used {name}.");
        if (side == Side.B && name.StartsWith("mcp__synclane", StringComparison.Ordinal))
            invalid.Add("The assistant without SyncLane used the synclane MCP server.");

        foreach (var key in PathInputs)
        {
            if (input.ValueKind == JsonValueKind.Object && Text(input, key) is { Length: > 0 } path)
                CheckPath(path, side, invalid, review);
        }

        if (name == "Bash" && input.ValueKind == JsonValueKind.Object && Text(input, "command") is { } command)
            CheckCommand(command, side, invalid, review);
    }

    private static void CheckPath(string path, Side side, List<string> invalid, List<string> review)
    {
        if (!path.StartsWith('/'))
            return;
        if (SyncLaneFolders.Any(folder => Under(path, folder)))
        {
            if (side == Side.B)
                invalid.Add($"The assistant without SyncLane opened {path}.");
            return;
        }

        if (!Allowed.Any(root => Under(path, root)))
            review.Add(path);
    }

    private static void CheckCommand(string command, Side side, List<string> invalid, List<string> review)
    {
        foreach (Match url in Url().Matches(command))
        {
            if (!Hosts.Contains(url.Groups["host"].Value))
                invalid.Add($"The assistant reached {url.Groups["host"].Value}, which it was not given.");
        }

        if (side == Side.B && command.Contains("synclane", StringComparison.OrdinalIgnoreCase))
            invalid.Add($"The assistant without SyncLane ran a command that names it: {Shorten(command)}");

        foreach (Match path in AbsolutePath().Matches(command))
        {
            var value = path.Value;
            if (SyncLaneFolders.Any(folder => Under(value, folder)) || Allowed.Any(root => Under(value, root)) || value.StartsWith("/dev/", StringComparison.Ordinal))
                continue;
            if (value.StartsWith("/home/", StringComparison.Ordinal) || value.StartsWith("/root", StringComparison.Ordinal) ||
                value.StartsWith("/Users/", StringComparison.Ordinal))
                review.Add(value);
        }
    }

    /// <summary>On side B, no project may reference SyncLane.</summary>
    private static void CheckFolder(string folder, Side side, List<string> invalid)
    {
        if (!Directory.Exists(folder))
        {
            invalid.Add($"The folder {folder} does not exist.");
            return;
        }

        if (side == Side.B && Packages(folder).Any(package => package.StartsWith("SyncLane", StringComparison.OrdinalIgnoreCase)))
            invalid.Add("The contestant without SyncLane references a SyncLane package.");
    }

    /// <summary>Lines of code and configuration the assistant left, by kind, leaving out what a build makes.</summary>
    private static Dictionary<string, int> Lines(string folder)
    {
        var lines = Counted.ToDictionary(extension => extension, _ => 0);
        foreach (var file in Files(folder))
        {
            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (lines.ContainsKey(extension))
                lines[extension] += File.ReadLines(file).Count(line => line.Trim().Length > 0);
        }

        return lines;
    }

    private static List<string> Packages(string folder) =>
        Files(folder).Where(file => file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .SelectMany(References)
            .Distinct().Order(StringComparer.Ordinal).ToList();

    /// <summary>A project's packages; one that is not even XML has none, and its build will say why.</summary>
    private static IEnumerable<string> References(string project)
    {
        try
        {
            return XDocument.Load(project).Descendants().Where(element => element.Name.LocalName == "PackageReference")
                .Select(reference => $"{reference.Attribute("Include")?.Value} {reference.Attribute("Version")?.Value}".Trim()).ToList();
        }
        catch (System.Xml.XmlException)
        {
            return [];
        }
    }

    private static IEnumerable<string> Files(string folder) =>
        !Directory.Exists(folder)
            ? []
            : Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(file =>
            {
                var relative = Path.GetRelativePath(folder, file).Split(Path.DirectorySeparatorChar);
                return relative[^1] != "generation.json" && !relative.Any(part => part is "bin" or "obj" or "out" or "publish" || part.StartsWith('.'));
            });

    private static bool Under(string path, string root) =>
        path == root || path.StartsWith(root + "/", StringComparison.Ordinal);

    private static JsonElement? Parse(string line)
    {
        if (line.Trim().Length == 0)
            return null;
        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static long Tokens(JsonElement usage, string name) => (long)(Number(usage, name) ?? 0);

    // A step that resumes the session reports the session's cost so far, while its tokens are its own; its part is what
    // the cost grew by since the step before.
    private static double? StepCost(List<JsonElement> results, int index)
    {
        if (Number(results[index], "total_cost_usd") is not { } cost)
            return null;
        var session = Text(results[index], "session_id");
        var before = index > 0 && session is not null && Text(results[index - 1], "session_id") == session
            ? Number(results[index - 1], "total_cost_usd") ?? 0
            : 0;
        return Math.Round(Math.Max(0, cost - before), 2);
    }

    // A total only when every step reported its part; a step stopped before it could say leaves it unknown.
    private static double? Sum(IEnumerable<double?> parts)
    {
        var known = parts.ToList();
        return known.Count > 0 && known.All(part => part is not null) ? Math.Round(known.Sum(part => part!.Value), 2) : null;
    }

    private static string Shorten(string command) =>
        command.Length <= 120 ? command : command[..120] + "…";

    [GeneratedRegex(@"https?://(?<host>[A-Za-z0-9.\-]+)")]
    private static partial Regex Url();

    [GeneratedRegex(@"(?<![\w.~-])/[A-Za-z0-9._\-/]+")]
    private static partial Regex AbsolutePath();

    /// <summary>The generation as a short text, for the terminal and the results.</summary>
    public static string Describe(GenerationReport generation, string name)
    {
        var text = new System.Text.StringBuilder();
        var culture = CultureInfo.InvariantCulture;
        text.AppendLine(culture, $"## {name}: side {generation.Side}, {generation.Model ?? "unknown model"}, Claude Code {generation.ClaudeCode ?? "?"}, ended {generation.Ended}");
        text.AppendLine(culture, $"- {(generation.Counts ? "Counts." : "Does not count:")}{(generation.Builds is { } built ? built ? " Builds." : " Does not build." : "")}");
        foreach (var reason in generation.Invalid)
            text.AppendLine(culture, $"  - {reason}");
        text.AppendLine(culture, $"- {generation.Minutes?.ToString(culture) ?? "?"} min, {generation.Turns?.ToString(culture) ?? "?"} turns, {generation.ToolCalls} tool calls, ${generation.CostUsd?.ToString("0.00", culture) ?? "?"}");
        if (generation.Steps.Count > 1)
            text.AppendLine(culture, $"- Steps: {string.Join("; ", generation.Steps.Select((step, index) => $"{index + 1}: {step.Ended}, {step.Minutes?.ToString(culture) ?? "?"} min, ${step.CostUsd?.ToString("0.00", culture) ?? "?"}"))}");
        text.AppendLine(culture, $"- Tokens: {generation.InputTokens:N0} in, {generation.OutputTokens:N0} out, {generation.CacheReadTokens:N0} read from cache, {generation.CacheWriteTokens:N0} written to it");
        text.AppendLine(culture, $"- Lines: {string.Join(", ", generation.Lines.Where(pair => pair.Value > 0).Select(pair => $"{pair.Value:N0} {pair.Key}"))}");
        text.AppendLine(culture, $"- Packages: {(generation.Packages.Count == 0 ? "none" : string.Join(", ", generation.Packages))}");
        if (generation.Review.Count > 0)
            text.AppendLine(culture, $"- Read outside its folders, to look at: {string.Join(", ", generation.Review)}");
        return text.ToString();
    }
}
