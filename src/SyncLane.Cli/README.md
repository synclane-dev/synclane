<!-- mcp-name: io.github.synclane-dev/synclane -->

# synclane

Turns a curl that works into a SyncLane recipe, tests the recipe without a database, and rehearses a year's worth of faults with it before it goes live.

```bash
dotnet tool install --global SyncLane.Cli
```

## From a curl to a recipe

Copy a request from the API's documentation or your browser and paste it after `synclane init`:

```bash
synclane init curl "https://api.example-shop.com/v1/orders?updated_since=2026-10-01" \
  -H "Authorization: Bearer $SHOP_TOKEN"
```

`init` sends the request once and writes `orders.jsonc` from the answer:
- where the records are;
- how the API pages;
- which parameter takes the time window;
- which headers say how many requests are left.

Every guess carries a comment that says why. The token in the curl is never written: the recipe names a credential instead.

## Testing a recipe

```bash
synclane test orders.jsonc
```

`test` runs the recipe for two pages through the same code your application uses, with no database. It reports:
- the fields it found;
- whether the record key is unique;
- whether page 2 brought new records;
- whether the API keeps to the recipe's time window, and by which of a record's dates;
- what else to change before you use it, such as a page size the API does not give.

It never prints record values, cursors or credentials. It exits with 1 when the recipe does not work, so it can run in CI.

Credentials come from environment variables such as `SYNCLANE_EXAMPLE_SHOP_TOKEN`, or from a prompt that does not echo.

## Rehearsing a recipe

```bash
export SYNCLANE_REHEARSAL_DB="Host=localhost;Username=postgres"
synclane rehearse orders.jsonc --every 15m
```

`rehearse` runs the recipe with the real engine against a local twin of its API, on a clock that jumps, while records change under the reader, processes die and the API and the database go away. In about a minute it says:
- whether a record was lost or left old;
- why, if one was;
- which setting or change to the recipe keeps it. A setting is named only after it was tried.

It sends nothing to the real API and asks for no credential. It needs a PostgreSQL on which it may create databases; it drops them afterwards. It exits with 1 when a record was lost, so it can run in CI. How to read its report, and what passing does not say: [docs/recipes.md](https://github.com/synclane-dev/synclane/blob/main/docs/recipes.md#rehearsing-before-you-go-live).

## With an AI assistant

`synclane mcp` serves `init`, `test`, `rehearse` and a recipe check to an AI assistant over the Model Context Protocol, with the recipe guide, the JSON Schema, the error catalog and, part by part, the guide to adding the recipe to your application. Add it to the assistant's MCP settings:

```json
{ "mcpServers": { "synclane": { "command": "synclane", "args": ["mcp"] } } }
```

With the .NET 10 SDK it runs without installing anything, as `"command": "dnx", "args": ["SyncLane.Cli@0.15.0", "--yes", "mcp"]`. It is listed in the MCP Registry as `io.github.synclane-dev/synclane`, and the "MCP Server" tab of this page gives the settings for VS Code and Visual Studio.

It runs on your machine with your own assistant: no AI service is called and no port is opened, except on the loopback address while a rehearsal runs. The tools work only in the folder the server starts in (or `--folder`), and return what the commands print: structure, never data or credentials. Write a token as `$NAME` in the curl and set the variable in the server's environment, so it never enters the conversation. Setup for several assistants: [docs/ai.md](https://github.com/synclane-dev/synclane/blob/main/docs/ai.md).

With `--server https://app.example.com/synclane` it also reads the monitor of a running application and answers "is something wrong?" (`synclane_status`), "why is this customer's data old?" (`synclane_owner`), "which jobs fail?" (`synclane_jobs`) and "what changed?" (`synclane_activity`). It sends only `GET`, takes its token from `SYNCLANE_SERVER_BEARER`, and leaves out error texts and owners' names unless `--include text` or `--include names` adds them. See [Asking about a running application](https://github.com/synclane-dev/synclane/blob/main/docs/ai.md#asking-about-a-running-application).

## More

- Recipes, credentials and every option: [docs/recipes.md](https://github.com/synclane-dev/synclane/blob/main/docs/recipes.md)
- For AI assistants: [llms.txt](https://github.com/synclane-dev/synclane/blob/main/llms.txt)
- Error codes `SL6xxx`: [docs/errors.md](https://github.com/synclane-dev/synclane/blob/main/docs/errors.md#the-synclane-command)
- The library the recipes run in: [SyncLane](https://www.nuget.org/packages/SyncLane)
