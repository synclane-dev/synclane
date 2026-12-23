using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SyncLane.Cli.Commands;
using SyncLane.Cli.Rehearsal;
using SyncLane.Http;

namespace SyncLane.Cli.Mcp;

/// <summary>
/// The tools <c>synclane mcp</c> gives an AI assistant. Each runs the same code as the command of its name, with the
/// terminal replaced by text the assistant reads, so what the commands never print (records, cursors, URLs with keys,
/// credentials) the tools never return. Files are read and written only inside the folder the server started in.
/// </summary>
internal sealed partial class RecipeTools(CliHost host)
{
    public const string Instructions =
        """
        SyncLane recipes describe, in JSON, how to read one API resource page by page into a database. To write one:
        1. Call synclane_recipe_guide, then for the parts it names that this API needs; synclane_recipe_schema has every field.
        2. Ask the person for a curl command that works, then call synclane_init with it. It sends that request once and
           writes a draft with a comment beside every field it guessed.
        3. Fix what its notes say, and check the file with synclane_check.
        4. Run synclane_test: it fetches two pages and reports the records' fields, whether the key is unique and whether
           paging works. It reports structure, never data.
        5. Run synclane_rehearse with the settings the job type will have. It says whether that recipe with those settings
           would lose records to changes, outages and restarts, why, and what keeps them. Change what it names and run it
           again until it passes. It needs a PostgreSQL the person names in SYNCLANE_REHEARSAL_DB in this server's
           environment; if that is not set, tell the person, and never ask for the connection string here.
        6. Add the recipe to the person's application: call synclane_integration_guide, which gives the rules, the code of
           the usual case and a check at its end. Follow it rather than memory, and use only calls it shows.
        Credentials never go in a recipe or in this conversation. If the curl needs a token or key, ask the person to put
        it in an environment variable of this server and write $NAME in the curl instead; synclane_init reads it there.
        synclane_test names the variables a recipe's credential needs, and takes the names the environment has instead. An error code such as SL5106 is explained by
        synclane_explain_error.
        """;

    private const string OtherNames =
        "If the environment has them under other names, call again with those names in 'variables'. A variable this server was " +
        "started without cannot be read: the person sets it and restarts the server.";

    /// <summary>A rehearsal's clock moves only while nothing in the process works, so two at once would hold each other up.</summary>
    private static readonly SemaphoreSlim OneRehearsal = new(1, 1);

    public static McpServerOptions Options(CliHost host)
    {
        var tools = new RecipeTools(host);
        return new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "synclane", Version = Version() },
            ServerInstructions = Instructions,
            ToolCollection =
            [
                McpServerTool.Create(tools.InitAsync, new()
                {
                    Name = "synclane_init",
                    Description = "Turns a working curl into a recipe file: sends the request once, to the URL in the curl, and writes a " +
                                  "draft with a comment beside every guessed field. Returns what it wrote. $NAME in the curl is read " +
                                  "from this server's environment, so a token never has to appear in the conversation.",
                    OpenWorld = true,
                    Destructive = false
                }),
                McpServerTool.Create(tools.TestAsync, new()
                {
                    Name = "synclane_test",
                    Description = "Runs a recipe for two pages against the real API, without a database, and reports its records' " +
                                  "fields, whether the key is unique and whether page 2 brought new records. Asks up to six more times whether the API " +
                                  "keeps to the time window, by which date, and to the page size, and lists what to change. A parameter's name " +
                                  "comes from the API's documentation: write it into the recipe and test again. Structure only, never data.",
                    OpenWorld = true,
                    ReadOnly = true
                }),
                McpServerTool.Create(tools.RehearseAsync, new()
                {
                    Name = "synclane_rehearse",
                    Description = "Runs a recipe through a year's worth of faults: records that change while they are read, late changes, " +
                                  "outages, crashes and deploys, on the real engine against a local twin of the API. Says whether a record " +
                                  "was lost or left old, why, and which setting or change to the recipe keeps it, once that was tried. " +
                                  "Takes about 20 seconds, and up to two minutes when it finds a loss. Sends nothing to the real API. " +
                                  "Works in databases of its own on the PostgreSQL in this server's SYNCLANE_REHEARSAL_DB.",
                    OpenWorld = false,
                    Destructive = false
                }),
                McpServerTool.Create(tools.CheckAsync, new()
                {
                    Name = "synclane_check",
                    Description = "Checks a recipe file without sending anything: every problem, with how to fix it.",
                    ReadOnly = true,
                    OpenWorld = false
                }),
                McpServerTool.Create(tools.Schema, new()
                {
                    Name = "synclane_recipe_schema",
                    Description = "The JSON Schema of a recipe, with a description of every field and value.",
                    ReadOnly = true,
                    OpenWorld = false
                }),
                McpServerTool.Create(tools.RecipeGuidance, new()
                {
                    Name = "synclane_recipe_guide",
                    Description = "The guide to writing recipes. Call it without parts first, for what every recipe has (request, records, window, paging, " +
                                  "authentication, rate limits) and the names of the other parts: OAuth 2.0, paging by change time, tables, deleted records.",
                    ReadOnly = true,
                    OpenWorld = false
                }),
                McpServerTool.Create(tools.IntegrationGuidance, new()
                {
                    Name = "synclane_integration_guide",
                    Description = "How to add SyncLane and a recipe to a .NET application: the packages, the owner source, credentials, the " +
                                  "registration, the first run and how to check it. Call it without parts first, for the rules, the usual " +
                                  "case in full and the names of the other parts: handlers, several processes, moving from an existing sync, upgrades.",
                    ReadOnly = true,
                    OpenWorld = false
                }),
                McpServerTool.Create(tools.ExplainError, new()
                {
                    Name = "synclane_explain_error",
                    Description = "What a SyncLane error code (such as SL5106) means, and how to fix it.",
                    ReadOnly = true,
                    OpenWorld = false
                })
            ]
        };
    }

    public async Task<string> InitAsync(
        [Description("The curl command, as copied from a browser's developer tools or an API's documentation. Write $NAME where a secret goes.")]
        string curl,
        [Description("The file to write, inside the folder. By default the resource's name with .jsonc.")]
        string? file = null,
        [Description("Replace the file if it exists.")]
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(curl);

        string? written = null;
        var text = await CaptureAsync(Expand(curl), async captured =>
        {
            var (code, path) = await InitCommand.WriteAsync([], file, force, captured, cancellationToken, Outside);
            written = path;
            return code;
        });

        return written is null ? text : $"{text}\n--- {Path.GetFileName(written)} ---\n{await File.ReadAllTextAsync(written, cancellationToken)}";
    }

    public async Task<string> TestAsync(
        [Description("The recipe file, inside the folder.")]
        string file,
        [Description("The owner key to test with, for a recipe that uses {{owner.*}}.")]
        string? owner = null,
        [Description("How far back the window reaches: a length such as 7d, 12h or 30m, or a date.")]
        string since = "7d",
        [Description("The owner's values, for a recipe that uses {{owner.name}}, such as { \"region\": \"eu\" }. Not secrets.")]
        Dictionary<string, string>? values = null,
        [Description("Where this server's environment has the credential under other names than the test reads: the name it reads, and the name " +
                     "to read instead, such as { \"SYNCLANE_SHOP_CLIENT_ID\": \"SHOP_CLIENT_ID\" }. Names only, never a value.")]
        Dictionary<string, string>? variables = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (Outside(file) is { } outside)
            return Failed(outside);

        var text = await CaptureAsync(null, captured => TestCommand.RunAsync(
            file, owner, since, captured.Reading(name => captured.Environment(variables?.GetValueOrDefault(name) ?? name)), cancellationToken, values));

        return text.Contains(CliErrorCodes.CredentialNotGiven, StringComparison.Ordinal) ? $"{text}\n\n{OtherNames}" : text;
    }

    public async Task<string> RehearseAsync(
        [Description("The recipe file, inside the folder.")]
        string file,
        [Description("How often the job type will run: a length such as 15m, 1h or 1d.")]
        string every = "15m",
        [Description("The overlap the job type will have. Leave it out for the one that is right for the recipe.")]
        string? overlap = null,
        [Description("The slice the job type will have. Left out, 1d.")]
        string? slice = null,
        [Description("The path that will be given to KeyedBy(...).")]
        string keyedBy = RehearsalSettings.DefaultKey,
        [Description("The path that will be given to VersionedBy(...), or none for a table without one.")]
        string versionedBy = RehearsalSettings.DefaultVersion,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (Outside(file) is { } outside)
            return Failed(outside);

        await OneRehearsal.WaitAsync(cancellationToken);
        try
        {
            // One world: some assistants give a tool a minute.
            var asked = new RehearseCommand.Asked(every, overlap, slice, keyedBy, versionedBy, Worlds: 1);
            var passed = false;
            var text = await CaptureAsync(null, async captured =>
            {
                var code = await RehearseCommand.RunAsync(file, asked, captured.Reading(host.Environment), cancellationToken);
                passed = code == 0;
                return code;
            }, progress);

            return passed
                ? $"{text}\n\nThis was one world, and one can go well by luck. Before the recipe goes live, run 'synclane rehearse' with the same settings in a terminal: it lives three."
                : text;
        }
        finally
        {
            OneRehearsal.Release();
        }
    }

    public async Task<string> CheckAsync(
        [Description("The recipe file, inside the folder.")]
        string file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (Outside(file) is { } outside)
            return Failed(outside);

        var path = Path.GetFullPath(file, host.Directory);
        if (!File.Exists(path))
            return Failed(CliErrors.RecipeFileMissing(file));

        var parsed = HttpRecipe.Parse(await File.ReadAllTextAsync(path, cancellationToken));
        return parsed.Succeeded
            ? $"{file} is a valid recipe for {parsed.Value!.Name}. Next: synclane_test, then synclane_rehearse."
            : $"{file} has {parsed.Errors.Count} problems:\n{string.Join('\n', parsed.Errors)}";
    }

    public string Schema() => HttpRecipe.JsonSchema;

    public string RecipeGuidance(
        [Description("The parts to read, by the names the first call lists, such as oauth-20 or paging-by-change-time. Leave it out on the first call.")]
        string[]? parts = null) =>
        Guide.Recipes.Read(parts);

    public string IntegrationGuidance(
        [Description("The parts to read, by the names the first call lists, such as step-3-the-owner-source or step-4b. Leave it out on the first call.")]
        string[]? parts = null) =>
        Guide.Integrating.Read(parts);

    public string ExplainError(
        [Description("The code, such as SL5106.")]
        string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var wanted = code.Trim().ToUpperInvariant();
        if (!Documents.IsErrorCode(wanted))
            return $"'{code}' is not a SyncLane error code; codes look like SL5106.";

        return Documents.Explain(wanted) is { } row
            ? $"{wanted} ({row.Kind})\nCause: {row.Cause}\nFix: {row.Fix}"
            : $"{wanted} is not a code this version knows. Newer versions add codes; see docs/errors.md in the repository.";
    }

    /// <summary>Replaces <c>$NAME</c> and <c>${NAME}</c> with the variable's value, where it is set; leaves the rest.</summary>
    internal string Expand(string curl) =>
        Variable().Replace(curl, match => Sendable(match.Groups["name"].Value) is { Length: > 0 } value ? value : match.Value);

    /// <summary>The refusal for a path outside the folder, or <c>null</c> for one inside it.</summary>
    internal SyncError? Outside(string file)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(host.Directory)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(file, host.Directory).StartsWith(folder, StringComparison.Ordinal) ? null : CliErrors.PathOutsideFolder(file);
    }

    /// <summary>Runs a command with its terminal replaced by text, and returns that text, first line saying whether it worked.</summary>
    private async Task<string> CaptureAsync(string? piped, Func<CliHost, Task<int>> run, IProgress<ProgressNotificationValue>? progress = null)
    {
        using var output = new ReportingWriter(progress);
        using var error = new StringWriter();
        var captured = new CliHost
        {
            Out = output,
            Error = error,
            Directory = host.Directory,
            Piped = piped is null ? null : new StringReader(piped),
            AskSecret = null,
            Environment = Sendable,
            Network = host.Network,
            Time = host.Time
        };

        var code = await run(captured);
        var text = new StringBuilder(code == 0 ? "Done.\n" : "Failed.\n").Append(output).Append(error);
        return text.ToString().TrimEnd();
    }

    /// <summary>
    /// What the tools that send requests may read from the environment. The conversation gives them the address, so the
    /// rehearsal's connection string, which can hold a password, is not among it.
    /// </summary>
    private string? Sendable(string name) =>
        name.Equals(RehearsalDatabase.Variable, StringComparison.OrdinalIgnoreCase) ? null : host.Environment(name);

    private static string Failed(SyncError error) => $"Failed.\n{error}";

    private static string Version() =>
        typeof(RecipeTools).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary>Keeps what a command writes, and passes each line on as it is written, so an assistant sees that a long one is at work.</summary>
    private sealed class ReportingWriter(IProgress<ProgressNotificationValue>? progress) : StringWriter(CultureInfo.InvariantCulture)
    {
        private int _lines;

        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (!string.IsNullOrWhiteSpace(value))
                progress?.Report(new ProgressNotificationValue { Progress = ++_lines, Message = value.Trim() });
        }
    }

    [GeneratedRegex(@"\$\{?(?<name>[A-Za-z_][A-Za-z0-9_]*)\}?")]
    private static partial Regex Variable();
}
