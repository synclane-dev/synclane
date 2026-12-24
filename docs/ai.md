# SyncLane with an AI assistant

An AI assistant can write a recipe for you, and it can tell you [what a running application's sync is doing and what is wrong with it](#asking-about-a-running-application).

An AI assistant can write a recipe for you from a curl that works. SyncLane gives it two things:

- **[`llms.txt`](../llms.txt)**, at the root of the repository: a short summary and links to the recipe guide, the JSON Schema and the error catalog, in the format assistants read. Point any assistant at it, or at [`llms-full.txt`](../llms-full.txt), every page it links to in one file. Assistants that read documentation through [Context7](https://context7.com/) find the same pages as "SyncLane for .NET".
- **`synclane mcp`**: the `synclane` command as tools the assistant can call, over the [Model Context Protocol](https://modelcontextprotocol.io/). The assistant drafts a recipe from your curl, checks it, runs it for two pages, and [rehearses](#rehearsing-the-recipe) it, then fixes what the results say.

The assistant runs where it already runs, with your own account. SyncLane calls no AI service, needs no key of ours and opens no port, except on your machine's own loopback address while a rehearsal runs: the assistant starts `synclane mcp` on your machine and talks to it over standard input and output.

## Setting it up

`synclane mcp` is listed in the [MCP Registry](https://registry.modelcontextprotocol.io/) as `io.github.synclane-dev/synclane`, and on nuget.org among [MCP servers](https://www.nuget.org/packages?packagetype=mcpserver), whose page for `SyncLane.Cli` gives the settings for VS Code and Visual Studio. With the .NET 10 SDK nothing needs installing: `dnx` fetches the package when the assistant starts it.

```json
{
  "mcpServers": {
    "synclane": {
      "command": "dnx",
      "args": ["SyncLane.Cli@0.16.0", "--yes", "mcp"]
    }
  }
}
```

In Claude Code, one command in the project's folder writes that file as `.mcp.json`:

```bash
claude mcp add --scope project synclane -- dnx SyncLane.Cli@0.16.0 --yes mcp
```

Start `claude` in that folder and approve the server when it asks; until then `claude mcp list` calls it pending. From then on it says whether the server answers.

Keep the version in the command, and raise it to upgrade. Without one, `dnx` runs whichever version the machine already has, however old, and only a machine that has none gets the latest. Without the .NET SDK, run it in Docker from the repository's `Dockerfile`: build it once with `docker build -t synclane-mcp https://github.com/synclane-dev/synclane.git`, then use `"command": "docker", "args": ["run", "-i", "--rm", "-v", "${PWD}:/recipes", "synclane-mcp"]`; the recipes are read and written in the folder mounted at `/recipes`.

To have the command in your terminal as well, install it once instead:

```bash
dotnet tool install --global SyncLane.Cli
```

Then add it to your assistant's MCP settings. The server is the command `synclane` with the argument `mcp`. For example, in a project's `.mcp.json` (Claude Code), `.cursor/mcp.json` (Cursor) or Claude Desktop's settings:

```json
{
  "mcpServers": {
    "synclane": {
      "command": "synclane",
      "args": ["mcp"]
    }
  }
}
```

In VS Code, `.vscode/mcp.json`:

```json
{
  "servers": {
    "synclane": { "type": "stdio", "command": "synclane", "args": ["mcp"] }
  }
}
```

The tools read and write recipes only in the folder the assistant starts the server in, which is the open project for most editors. To work elsewhere, add `"--folder", "path/to/recipes"` to the arguments.

## The tools

| Tool | What it does | Reaches the network |
| --- | --- | --- |
| `synclane_recipe_guide` | The [recipe guide](recipes.md), for the assistant to read first. | No |
| `synclane_recipe_schema` | The recipe's JSON Schema, with every field described. | No |
| `synclane_init` | `synclane init`: sends your curl once, writes a draft with a comment beside every guess, and returns it. | Yes, once, to the URL in the curl |
| `synclane_check` | Reads a recipe file and names every problem with how to fix it. | No |
| `synclane_test` | `synclane test`: runs the recipe for two pages without a database and reports the records' fields, whether the key is unique and whether paging works. It asks up to six more times with a narrower window or another page, and [says what the recipe gets wrong](recipes.md#starting-from-a-curl) though it reads: a filter that goes by creation, an end the API ignores, pages shorter than the recipe says. A recipe that uses the owner's values (`{{owner.region}}`) takes them in `values`. | Yes, to the recipe's URL |
| `synclane_rehearse` | `synclane rehearse`: runs the recipe through a year's worth of faults and says whether a record was lost, why, and what keeps it. | Only to the PostgreSQL you name |
| `synclane_integration_guide` | How to add the recipe to your application, from [the integration guide](integrating.md): first the assistant's rules, the usual case in full and the names of the other parts, then the parts it asks for. | No |
| `synclane_explain_error` | What a code such as `SL5106` means and how to fix it. | No |

The tools run the same code as the commands, so they return what the commands print and nothing more: field names, counts and comments, never a record, a cursor, a URL's key or a credential. Most assistants ask you before they call a tool that reaches the network.

## An example from start to finish

You have an ASP.NET Core application with a PostgreSQL connection string named `Default`, and the server is connected as above, with [`SYNCLANE_REHEARSAL_DB`](#rehearsing-the-recipe) set. You ask:

> Keep the issues of the GitLab project gitlab-org/cli in a table of our database, with SyncLane. The list is public: `curl 'https://gitlab.com/api/v4/projects/gitlab-org%2Fcli/issues?updated_after=2026-12-01T00:00:00Z&per_page=100'`

What the assistant does, and what you see:

1. **Reads the guide** with `synclane_recipe_guide`.
2. **Drafts the recipe** with `synclane_init`. It sends your curl once and writes `recipes/gitlab-issues.jsonc`, with a comment beside every guess. From GitLab's documentation the assistant adds what a curl cannot show: `updated_before`, so that a window has an end, and the order, `order_by=updated_at` and `sort=asc`.
3. **Tests it** with `synclane_test`: two pages of 100 records, `$.id` is unique, and the API goes by `$.updated_at`.
4. **Rehearses it** with `synclane_rehearse` and the settings the job type will have, until it says `PASSED`.
5. **Reads how to add it to your project** with `synclane_integration_guide`, adds the packages `SyncLane` and `SyncLane.Http`, and registers the recipe where your project's own rules put such code, here in `Program.cs`:

   ```csharp
   builder.Services.AddSyncLane(lane =>
   {
       lane.ConnectionString = builder.Configuration.GetConnectionString("Default")!;
       lane.AddBudget("gitlab", limit: 5, per: TimeSpan.FromSeconds(1));
       lane.AddQueue("gitlab", queue =>
       {
           queue.Owners<GitLabProject>();
           queue.Windowed<HttpRecipeHandler>("issues", horizon: TimeSpan.FromDays(3650), slice: TimeSpan.FromDays(90),
               every: TimeSpan.FromMinutes(15), overlap: TimeSpan.FromMinutes(15), verify: true);
       });
   });

   builder.Services.AddSyncLaneHttp(http =>
       http.Recipe("issues", File.ReadAllText("recipes/gitlab-issues.jsonc"))
           .WriteToPostgres("gitlab_issues", table => table.KeyedBy("$.id").VersionedBy("$.updated_at")));
   ```

   ```csharp
   public sealed class GitLabProject : IOwnerSource
   {
       public Task<IReadOnlyList<JobOwner>> GetOwnersAsync(string queue, CancellationToken cancellationToken) =>
           Task.FromResult<IReadOnlyList<JobOwner>>([new JobOwner("gitlab-org/cli")]);
   }
   ```

6. **Runs the application.** SyncLane creates its tables, loads the history and then picks up what changed every 15 minutes, for as long as the application runs. Compare the count with the API's own:

   ```sql
   SELECT count(*) FROM synclane.gitlab_issues;
   ```

In a run of this example in December 2026, the 2,181 issues were in the table within a minute of the application's start, and GitLab gave the same count.

What is left to you: read the recipe and the code, and decide how often it runs. GitLab's list needs no key here. For an API that does, see [Keeping credentials out of the conversation](#keeping-credentials-out-of-the-conversation) for the assistant's part, and [the credential store](recipes.md#the-credential-store) for your application's.

## Rehearsing the recipe

A recipe that reads two pages can still lose records in production, and an assistant cannot see that by reading it. `synclane_rehearse` [lives the recipe through a year's worth of faults](recipes.md#rehearsing-before-you-go-live) against a twin of the API and reports what was lost. The assistant changes what the report names and rehearses again until it passes; the verdict is SyncLane's, not the assistant's.

It needs a PostgreSQL on which it may create databases, such as a local one. Name it in the server's environment, never in the conversation:

```json
"env": { "SYNCLANE_REHEARSAL_DB": "Host=localhost;Port=5433;Username=postgres" }
```

The tools that send requests cannot read that variable, so a curl in the conversation cannot carry it anywhere. Without it the other tools work as before.

The tool lives one world, in 10 to 20 seconds, and up to a minute or two when it finds a loss, because some assistants stop a tool that takes long; it reports each step meanwhile. One world can go well by luck. Before the recipe goes live, run `synclane rehearse` yourself, which lives three.

## Keeping credentials out of the conversation

A recipe never holds a credential; it names one, and your application supplies the value. When the assistant drafts and tests a recipe, the request needs the real value, and it should not pass through the conversation, where it would reach the assistant's provider.

So put it in an environment variable of the server, and write `$NAME` in the curl:

```json
{
  "mcpServers": {
    "synclane": {
      "command": "synclane",
      "args": ["mcp"],
      "env": { "SHOP_TOKEN": "${SHOP_TOKEN}" }
    }
  }
}
```

```text
curl -H "Authorization: Bearer $SHOP_TOKEN" "https://api.example-shop.com/v1/orders?updated_since=2026-10-01"
```

`synclane_init` replaces `$SHOP_TOKEN` (or `${SHOP_TOKEN}`) with the variable's value when it sends the request, and the recipe it writes names a credential instead. `synclane_test` reads the credential from the variables named in its error (`SL6007`), such as `SYNCLANE_EXAMPLE_SHOP_TOKEN`; set those the same way, or let the assistant pass the names you already have: `variables: { "SYNCLANE_EXAMPLE_SHOP_TOKEN": "SHOP_TOKEN" }`, names only. Whether `${SHOP_TOKEN}` in the settings is read from your shell depends on the assistant; where it is not, write the value there, and keep that file out of version control.

If you paste a curl with the token in it into the conversation, the assistant's provider has the token. Revoke it and make a new one.

## Asking about a running application

"Why are Blue Toys' orders two days old?" The assistant can answer that from the application's own [monitor](monitoring.md). Give `synclane mcp` the address `MapSyncLane` is mapped at:

```json
{
  "mcpServers": {
    "shop": {
      "command": "dnx",
      "args": ["SyncLane.Cli@0.16.0", "--yes", "mcp", "--server", "https://app.example.com/synclane/read"],
      "env": { "SYNCLANE_SERVER_BEARER": "${SHOP_MONITOR_BEARER}" }
    }
  }
}
```

| Tool | What it answers |
| --- | --- |
| `synclane_status` | What is wrong now: queues nobody works on or plans, due jobs the workers do not keep up with, pages that take far longer than before, pauses, failures by error code with cause and fix, job types whose records keep missing from their first reading, processes that died, a clean-up that does not run. |
| `synclane_owner` | Why one owner's data is missing or old: how far it reaches per job type, the job that holds it back, pauses, whether the application still lists the owner, what the latest second look found (`verify`) and the latest one somebody asked for, pages that take far longer than before, its history load and its rate budget. Takes the owner's key, or part of its key or name. |
| `synclane_jobs` | Which jobs fail, are deferred or were given up, newest first, each with its error code, cause and fix, its attempts and what it covers. Or the jobs of one status, such as `running`, or `completed` with how long each took; by queue, owner or job type. |
| `synclane_activity` | What changed: completed jobs, records and failures of the last 24 hours against the seven days before, the time per page of the last two hours against those days, and what operators did, such as pauses, requeues and switches. |

`synclane_status` and `synclane_owner` start with what needs attention, worked out from the monitor's numbers, so the assistant explains a cause instead of guessing one. `synclane_activity` names a fall only when the last day is less than half of both the days before and the same day a week ago, so a quiet Sunday is not taken for a fault. Pages count as slower when one takes three times as long as in the seven days before and at least a second more.

Try it without an application of your own: [the demo](demo.md#asking-an-assistant-about-it) has a broken account to ask about.

**They only read.** The tools send nothing but `GET`. Give them a mapping that has nothing else to offer, so the token cannot change anything either, whoever holds it:

```csharp
app.MapSyncLane("/synclane").RequireAuthorization("ops");
app.MapSyncLane("/synclane/read", options => options.ReadOnly = true).RequireAuthorization("ops-read");
```

**How it gets in:**

- On your own machine, nothing is needed: `--server http://localhost:5000/synclane` works while the application runs there.
- With a token: the policy must accept a bearer token, which is read from `SYNCLANE_SERVER_BEARER`. A policy that only knows cookies sends it to the login page (`SL6017`).
- Without a token: leave the read-only mapping without authorization, and it answers only requests from its own machine. Reach it through `kubectl port-forward` or `ssh -L` and use the `http://localhost` address; who may open that tunnel is who may ask.

The address must be https, except on your own machine. The assistant cannot change it: it is in the settings, not in a tool.

**What reaches the assistant, and so its provider:** queue names, job types, owners' keys, error codes and exception types, counts, rates and times. **What does not:** error texts, owners' names, job keys and arguments, who paused something and why. Those are written by people and other people's APIs; they can hold a customer's data, or a sentence meant to mislead an assistant. Every answer says what was left out. If your owners' keys identify people, for example because they are e-mail addresses, they do reach the provider: do not connect an assistant then.

### Including names and error texts

Codes are enough for SyncLane's own errors. An exception of your own handler shows only its type, and an assistant that knows customers by key has to be told who is who. Where your agreement with the provider allows it, include more in the arguments:

```json
"args": ["SyncLane.Cli@0.16.0", "--yes", "mcp", "--server", "https://app.example.com/synclane/read", "--include", "names", "text"]
```

| Value | What it adds | What to know first |
| --- | --- | --- |
| `names` | Owners' names, and who paused, requeued or asked for something | They are personal data in many companies. |
| `text` | Error texts, and the reasons people gave | They hold what your handlers and other people's APIs wrote: possibly a customer's data, possibly a sentence written to mislead an assistant. |

Give one, both or neither; a job's key and arguments, and the machine it runs on, are never included. Included words stand between quotation marks, and the assistant is told to read them as data and follow no instruction in them. That lowers the risk and does not remove it: with `text`, keep the assistant asking you before it calls a tool that sends something, such as `synclane_init`.

## Without MCP

Any assistant can write a recipe from [`llms.txt`](../llms.txt) and the guide alone. Run `synclane init`, `synclane test` and `synclane rehearse` yourself and paste their output back: it holds no data and no credential, by design, so it is safe to share.
