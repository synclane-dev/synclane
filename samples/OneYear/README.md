# One-year test

A bench you can run yourself: a year of orders and changes on a shop API, synced into PostgreSQL, then compared order by order with what the API holds. It answers the question a load test cannot: after a year, is every record there, in its last version, once?

```bash
samples/OneYear/run.sh               # the published year, about two hours
samples/OneYear/run.sh --days 30     # a smoke run, about a quarter of an hour
```

It needs Docker with Compose v2 and `openssl`. It builds one image, starts PostgreSQL and the world, which starts SyncLane and puts it through the year's faults, prints the report, writes it to `samples/OneYear/results/` with the calendar of faults and the contestant's log, and removes the stack. It exits with 1 when a single order is missing, old, made up or held twice.

## A year counted in events, not in calendar time

The clock is not sped up. Sped up, SyncLane's leases, heartbeats and retry delays would shrink while the network and the database stayed as fast as they are, and the test would measure the bench. Everyone runs on the real clock instead, and a day is a fixed stretch of it (20 seconds by default): a year's orders, changes and failures arrive in about two hours. What depends on the calendar itself, such as clean-up after 90 days, is outside this test.

## The scenario

| | Default | Variable |
| --- | --- | --- |
| Days, and how long one lasts | 365 of 20 s | `DAYS` (or `--days`), `DAY_SECONDS` |
| Connected accounts | 20 | `ACCOUNTS` |
| New orders per account and day | 200: 1,460,000 in the year | `ORDERS_PER_DAY` |
| Changes to existing orders, as a share of new ones | 30%, most of them to recent orders | `CHANGE_SHARE` |
| The API's limit per account | 5 requests a second, 10 at once | `LIMIT`, `BURST` |
| Requests that fail with `503` | 1% | `FAILURE_RATE` |
| How long an access token lives; refresh tokens rotate | 120 s | `TOKEN_SECONDS` |
| How often contestants look for changes | every 10 s | `POLL_SECONDS` |
| How far each of SyncLane's windows starts before the last one ended | 60 s, or the period if longer: [api.md](api.md) says a change can take a minute to show up, and the [integration guide](../../docs/integrating.md) asks for at least the period for an API that pages by number | `OVERLAP_SECONDS` |
| Time to catch up after the year, before scoring | 180 s | `CATCH_UP_SECONDS` |
| Seed of the orders and changes | 2026 | `SEED` |

The API is described in [api.md](api.md), the same page any other contestant starts from. It pages by number, and its data changes while it is read, as on most real APIs.

## The faults

What a year in production brings, on a calendar made from the seed before the year starts, so every contestant meets the same faults at the same moments. Each is printed when it happens. A shorter run gets its share of each, and at least one. `FAULTS=0` runs a quiet year with only the `503`s.

| Fault | In a year | Variables |
| --- | --- | --- |
| The contestant's process is killed without warning, wherever it is, and started again 5 s later | 24 | `KILLS`, `RESTART_SECONDS` |
| A deploy: a new copy starts, both run for 30 s, then the old one is asked to stop (`SIGTERM`) | 12 | `DEPLOYS`, `DEPLOY_OVERLAP_SECONDS` |
| The contestant's database cannot be reached for 30 s: open connections break, new ones are refused | 4 | `DATABASE_OUTAGES`, `DATABASE_OUTAGE_SECONDS` |
| The API is down for 2 minutes: it answers `502`, or drops the connection | 4 | `API_OUTAGES`, `API_OUTAGE_SECONDS` |
| The API holds every account to 2 requests a second, without saying so, for 5 minutes | 6 | `HIDDEN_LIMITS`, `HIDDEN_LIMIT_SECONDS`, `HIDDEN_LIMIT`, `HIDDEN_BURST` |
| The token endpoint answers `503` for a minute | 3 | `TOKEN_OUTAGES`, `TOKEN_OUTAGE_SECONDS` |
| An account's owner disconnects it, and connects it again one to ten days later | 3 accounts | `DISCONNECTS` |
| A new account is connected with two years of orders (146,000) | 5 | `NEW_ACCOUNTS`, `HISTORY_DAYS` |
| An answer takes 45 s | 0.1% of requests | `SLOW_SHARE`, `SLOW_SECONDS` |
| A change reaches the list up to a minute late, as api.md says it may | 0.5% of changes | `LATE_SHARE`, `LATE_SECONDS` |

The world starts the contestant itself (`CONTESTANT_COMMAND`, this program as SyncLane by default, named in the report by `CONTESTANT`), with the environment api.md promises in "Running your program", so it can kill it, run two copies and start it again, as a process manager would. The contestant reaches its database through a small proxy in the world (`DATABASE_PROXY_PORT`), which is how the database is taken away without touching PostgreSQL. Only the API's behaviour and how the program is run are in api.md, deploys included, as a team knows how its own platform deploys; the kills and outages are not, as nobody announces them in production either.

## What is measured

- **The copy at the end.** Every order the API holds against the contestant's view `oneyear_orders(account, id, version)`: held as the API has it, missing, held in an older version, in a version the API never had, not in the API, held twice.
- **The same, by account.** Accounts connected all year, those disconnected and connected again, and those connected during the year with their history.
- **How late changes arrive.** The judge follows 1% of changes and looks every 5 seconds for their version in the contestant's view. The report gives the median, the 99th percentile away from faults and during them (a fault and the minute after it), and the worst, in seconds and in days of the test. A change made while its account was disconnected is left out: nobody can fetch it then.
- **How it came back.** After each kill, the time until the API served the next page, and the longest an account went without a page while it was connected.
- **How the API was treated.** Requests, `429`s, `503`s, `502`s, the busiest second of one account against its limit, requests of one account while another was still running, token exchanges, and spent refresh tokens sent again (apart from those its owner revoked).

## The contestant

`WithSyncLane` is what an application writes to sync this API with SyncLane: a recipe ([orders.jsonc](WithSyncLane/orders.jsonc)), one windowed job per account, `WriteToPostgres` keyed by order and versioned by `$.version`, an owner source that reads the connected accounts, and a credential store that keeps the rotated refresh token. The view over SyncLane's table is the only line written for the judge.

## Contestants written by an AI assistant

`WithSyncLane` was written by the people who wrote SyncLane and this bench, who knew what the year would bring. The question SyncLane has to answer is a different one: when an AI assistant writes the integration from the API's description alone, does it stay right for a year, and how much does it take to write, with SyncLane and without it? So the same model, given the same api.md, writes a contestant on each side:

- **Side A** uses SyncLane, from its packages and documentation and its MCP server.
- **Side B** uses whatever it likes from NuGet, except SyncLane.

```bash
samples/OneYear/generate.sh smoke    # a few minutes: the sign-in, the tools and the sandbox; freezes nothing
samples/OneYear/generate.sh a 1      # writes Contestants/a-1
samples/OneYear/generate.sh b 1      # writes Contestants/b-1
```

Each generation runs in a fresh container ([Generation/](Generation)) that holds the .NET SDK, `psql` and Claude Code, and nothing of this repository: no settings, memory, plugins or instructions of anyone's. The assistant gets the prompt ([prompt.md](Generation/prompt.md), with [side-a.md](Generation/side-a.md) or [side-b.md](Generation/side-b.md)) and api.md, a sandbox of the API with live data and an empty PostgreSQL to try against, and on side A SyncLane's packages, packed from this repository, and documentation. Nobody answers its questions or touches its code.

It writes in three steps, each a message in one session ([steps/](Generation/steps)): a first version that works end to end, then a complete copy kept correct over time, then a program ready to run for a year, as api.md says it is run. The steps say nothing api.md does not, and are the same on both sides. Between them a check that costs nothing decides whether the next step is worth paying for: after step 1 the program must hold orders after two minutes against a fresh sandbox, after step 2 a short, quiet world run must find nine orders in ten. A failed check ends the generation there, and `steps.txt` next to the contestant says where. The assistant never sees a check, and only the step at hand is in its folder. `generate.sh smoke` runs two small steps of a throwaway task first, so a broken sign-in or container costs minutes instead of a generation.

What it leaves is frozen in `Contestants/` as it is, and never edited: a contestant that does not build is reported as such.

The sandbox is `OneYear sandbox`: the API as api.md describes it, with its limit, its `503`s and its late changes, three accounts of which the last brings its history, and none of the year's faults, which api.md does not announce and the assistant is not told about.

The transcript is audited (`OneYear audit`). A generation does not count if the assistant had an MCP server other than `synclane` on side A or any on side B, searched or fetched the web, reached a host other than the sandbox, its database and NuGet, or, on side B, used SyncLane. Files it read outside the folders it was given are listed for a person to look at. The audit writes `generation.json` next to the contestant: the model, minutes, turns, tokens and cost, step by step and in total, the lines it wrote by kind, its packages, and whether it builds.

It needs Docker with Compose v2, openssl, the .NET SDK, and `ANTHROPIC_API_KEY` or `CLAUDE_CODE_OAUTH_TOKEN` (from `claude setup-token`, to use a Claude subscription). `MODEL` (`sonnet` by default), `STEP_MINUTES` (`30 45 45`) and `MAX_BUDGET_USD` (10 a step, with an API key only; a subscription stops at its own limit) change the model, how long each step may work and how much it may spend; a step stops at whichever limit comes first, and the audit says how it ended. The key or token reaches the container as an environment variable and nothing else; since the assistant's shell could print it, `generate.sh` replaces every copy in what the assistant left, its transcripts and its session before anything is frozen, and says in which files it found one. The transcript and the build stay in `results/generate/`.

A contestant that builds runs in the test like any other: `generate.sh` prints the `CONTESTANT` and `CONTESTANT_COMMAND` to start the world with.

## The files

| File | What it is |
| --- | --- |
| `Program.cs` | One program, four roles: `world`, `synclane`, `sandbox` and `audit`, and `gate`, the check between the steps of a generation |
| `World/` | The API, the year that changes its data, the token and limit bookkeeping, the calendar of faults and what carries them out (the contestant's processes, the database proxy), the judge, and the sandbox |
| `Verdict.cs`, `Report.cs` | The comparison with the truth, and the report |
| `WithSyncLane/` | The SyncLane contestant |
| `api.md` | The API, as every contestant gets it |
| `docker-compose.yml`, `Dockerfile`, `run.sh` | The bench |
| `Generation/`, `generate.sh` | Where an AI assistant writes a contestant, its prompt, and the audit of its transcript |
| `Contestants/` | The contestants AI assistants wrote, as they left them |

## Without Docker

With a PostgreSQL of your own:

```bash
export CLIENT_SECRET=$(openssl rand -hex 16) DAYS=30 RESULTS_DIR=$PWD/samples/OneYear/results \
       API_URL=http://127.0.0.1:5790 API_LISTEN=http://127.0.0.1:5790 \
       CONTESTANT_DB="Host=localhost;Username=postgres;Database=oneyear"
dotnet run --project samples/OneYear -- world
```

The database must exist and be empty. The world starts the contestant, and prints the report when the year and the catch-up are over.
