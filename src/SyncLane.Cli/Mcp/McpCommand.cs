using System.CommandLine;
using ModelContextProtocol.Server;

namespace SyncLane.Cli.Mcp;

/// <summary>
/// <c>synclane mcp</c>: serves the recipe tools to an AI assistant over standard input and output. The assistant starts
/// it, on the person's machine, with the person's own subscription; SyncLane calls no AI service and opens no port.
/// </summary>
internal static class McpCommand
{
    public static Command Create(CliHost host)
    {
        var folder = new Option<string?>("--folder")
        {
            Description = "The folder the tools read and write recipes in. By default, the folder the assistant starts the server in."
        };
        var server = new Option<string?>("--server")
        {
            Description = "The address MapSyncLane is mapped at in a running application, such as https://app.example.com/synclane. Adds tools that " +
                          $"read its monitor and change nothing. Its token, if it wants one, comes from {ServerConnection.TokenVariable}."
        };
        var include = new Option<string[]>("--include")
        {
            Description = "With --server, also give the assistant what is left out by default: 'names' for owners' names and who did something, 'text' " +
                          "for error texts and reasons. They reach the assistant's provider.",
            AllowMultipleArgumentsPerToken = true
        };
        include.AcceptOnlyFromAmong("names", "text");
        var command = new Command("mcp", "Serves the recipe tools to an AI assistant (MCP over standard input and output). Add it to the assistant's MCP settings; it is not meant to be typed.")
        {
            folder,
            server,
            include
        };
        command.SetAction((result, cancellationToken) => RunAsync(host, result.GetValue(folder), result.GetValue(server), cancellationToken, Included(result.GetValue(include))));
        return command;
    }

    internal static async Task<int> RunAsync(CliHost host, string? folder, string? server, CancellationToken cancellationToken, Shown shown = Shown.Nothing)
    {
        if (folder is not null && !Directory.Exists(Path.GetFullPath(folder, host.Directory)))
            return host.Fail(CliErrors.FolderMissing(folder));

        var connection = server is null ? null : ServerConnection.Create(host, server, shown);
        if (connection is { Succeeded: false })
            return host.Fail(connection.Errors);

        using var application = connection?.Value;
        var options = Options(folder is null ? host : host.In(Path.GetFullPath(folder, host.Directory)), application);
        await using var transport = new StdioServerTransport(options, loggerFactory: null);
        await using var session = McpServer.Create(transport, options);
        await session.RunAsync(cancellationToken);
        return 0;
    }

    /// <summary>The recipe tools, and with a running application to read, the tools that read it.</summary>
    internal static McpServerOptions Options(CliHost host, ServerConnection? application)
    {
        var options = RecipeTools.Options(ServerConnection.WithoutToken(host));
        if (application is null)
            return options;

        foreach (var tool in ServerTools.Create(application, host.Time))
            options.ToolCollection!.Add(tool);

        options.ServerInstructions = $"{ServerTools.Instructions(application.Shown)}\n\n{options.ServerInstructions}";
        return options;
    }

    internal static Shown Included(string[]? parts) =>
        (parts ?? []).Aggregate(Shown.Nothing, (shown, part) => shown | (part == "names" ? Shown.Names : Shown.Text));
}
