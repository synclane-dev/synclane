# One-year test

A bench you can run yourself: a year of orders and changes on a shop API, synced into PostgreSQL, then compared order by order with what the API holds. It answers the question a load test cannot: after a year, is every record there, in its last version, once?

```bash
samples/OneYear/run.sh               # the published year, about two hours
samples/OneYear/run.sh --days 30     # a smoke run, about a quarter of an hour
```

It needs Docker with Compose v2 and `openssl`. It builds one image, starts PostgreSQL, the world and SyncLane, prints the report, writes it to `samples/OneYear/results/`, and removes the stack. It exits with 1 when a single order is missing, old, made up or held twice.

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
| How far each of SyncLane's windows starts before the last one ended | as long as the period, as the [integration guide](../../docs/integrating.md) says for an API that pages by number | `OVERLAP_SECONDS` |
| Time to catch up after the year, before scoring | 180 s | `CATCH_UP_SECONDS` |
| Seed of the orders and changes | 2026 | `SEED` |

The API is described in [api.md](api.md), the same page any other contestant starts from. It pages by number, and its data changes while it is read, as on most real APIs.

## What is measured

- **The copy at the end.** Every order the API holds against the contestant's view `oneyear_orders(account, id, version)`: held as the API has it, missing, held in an older version, in a version the API never had, not in the API, held twice.
- **How late changes arrive.** The judge follows 1% of changes and looks every 5 seconds for their version in the contestant's view. The report gives the median, the 99th percentile and the worst, in seconds and in days of the test.
- **How the API was treated.** Requests, `429`s, `503`s, the busiest second of one account against its limit, requests of one account while another was still running, token exchanges, and spent refresh tokens sent again.

## The contestant

`WithSyncLane` is what an application writes to sync this API with SyncLane: a recipe ([orders.jsonc](WithSyncLane/orders.jsonc)), one windowed job per account, `WriteToPostgres` keyed by order and versioned by `$.version`, an owner source that reads the connected accounts, and a credential store that keeps the rotated refresh token. The view over SyncLane's table is the only line written for the judge.

## The files

| File | What it is |
| --- | --- |
| `Program.cs` | One program, two roles: `world` and `synclane` |
| `World/` | The API, the year that changes its data, the token and limit bookkeeping, and the judge |
| `Verdict.cs`, `Report.cs` | The comparison with the truth, and the report |
| `WithSyncLane/` | The SyncLane contestant |
| `api.md` | The API, as every contestant gets it |
| `docker-compose.yml`, `Dockerfile`, `run.sh` | The bench |

## Without Docker

With a PostgreSQL of your own and two terminals:

```bash
export CLIENT_SECRET=$(openssl rand -hex 16) DAYS=30 RESULTS_DIR=$PWD/samples/OneYear/results \
       API_URL=http://127.0.0.1:5790 API_LISTEN=http://127.0.0.1:5790 \
       CONTESTANT_DB="Host=localhost;Username=postgres;Database=oneyear"
dotnet run --project samples/OneYear -- world       # first terminal
dotnet run --project samples/OneYear -- synclane    # second terminal, same variables
```

The database must exist and be empty. The world prints the report when the year and the catch-up are over.
